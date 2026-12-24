import { stat, readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { Api, control } from '../support/api'
import { e2eDir, restartHost, scalar, sql } from '../support/env'
import { expect, test } from '../support/fixtures'
import { addsOf, hostState, runCheckpoints, runSweep, waitForQuietQueue } from '../support/recovery'
import {
  addLibraryRoot,
  addTitle,
  assetsOf,
  libraryFiles,
  makeTree,
  removeTitle,
  searchTarget,
  setIndexer,
  targetOf,
  waitForAsset,
} from '../support/world'

// T19: restart the host during a scan and during an import, and with a file missing.
// Expected: seeding the host was responsible for resumes, a missing file is never fetched again, and the work reconciles once.
//
// What goes away here is real: the host's own process, asked to stop or killed, over the same database and the same disk.
// The scans, the imports, ffprobe and the files are real as well. The transfer engine is a scripted one inside the test host that keeps
// its torrents in a file, as the separate process it stands for keeps them: "the engine starts again with nothing in it" empties that
// file. No sidecar, no libtorrent and no container takes part; those are what scripts/recovery-drill is for.
// Switches of the test host hold the scan and the import part of the way, so that they are certainly running when the process goes.

/** What makes a transfer the one it was: its row, its torrent, where it is, and everything it has given and taken since it was added. */
const transferOf = (workId: string) =>
  sql(`select id, info_hash, state, progress, all_time_download, all_time_upload, seeding_seconds, created_at
       from downloads.download_tasks where work_id = '${workId}'`)

/** Everything that was ever asked for a title: a file fetched again, or a goal to find one, adds to these. */
const askedFor = (workId: string) => ({
  goals: sql(`select id, state from acquisition.acquisition_intents where work_id = '${workId}' order by id`),
  attempts: scalar(`select count(*) from acquisition.acquisition_attempts a join acquisition.acquisition_intents i on i.id = a.intent_id where i.work_id = '${workId}'`),
  transfers: scalar(`select count(*) from downloads.download_tasks where work_id = '${workId}'`),
  imports: scalar(`select count(*) from import.import_jobs where work_id = '${workId}'`),
})

/** Waits until a look at every transfer has gone by: the row it leaves is written after the engine answered. */
async function lookAtTransfers(api: Api): Promise<void> {
  const looks = () => Number(scalar(`select count(*) from operations.command where command_type = 'downloads.save-checkpoints' and state = 'Completed'`))
  const before = looks()
  await runCheckpoints()
  await expect.poll(looks, { message: 'a look at every transfer', timeout: 30_000 }).toBeGreaterThan(before)
  await waitForQuietQueue(api)
}

for (const { how, kill } of [
  { how: 'by a restart', kill: false },
  { how: 'by the process being killed', kill: true },
]) {
  test(`T19 a scan interrupted ${how} is finished once, with each file recorded once`, async ({ admin }, { repeatEachIndex }) => {
    // The same content under many names.
    const files: Record<string, string> = {}
    for (let i = 1; i <= 40; i++) files[`Reel ${String(i).padStart(2, '0')}.mkv`] = i % 2 ? 'episode-1.mkv' : 'episode-2.mkv'
    const folder = await makeTree(`t19-scan-${kill ? 'killed' : 'stopped'}-${repeatEachIndex}`, files)
    const root = await addLibraryRoot(admin, `Interrupted scan ${how}`, folder)

    // The host's walk stands still a few entries in, so the scan is certainly running when the process goes away.
    await control('POST', '/library/stall', { stall: true })
    let scanId: string
    try {
      scanId = (await admin.post<{ id: string }>(`/api/imports/library/roots/${root.id}/scans`)).id
      await expect
        .poll(() => scalar(`select state from import.library_scans where id = '${scanId}'`), { message: 'the scan to be running', timeout: 30_000 })
        .toBe('Running')
      await expect
        .poll(async () => (await control<{ walks: { waiting: number } }>('GET', '/state')).walks.waiting, { message: 'the walk to stand still' })
        .toBeGreaterThanOrEqual(1)
      // Interrupted, not finished: nothing is recorded yet and the scan has not ended.
      expect(scalar(`select count(*) from import.library_files where root_id = '${root.id}'`)).toBe('0')
      expect(scalar(`select finished_at is null from import.library_scans where id = '${scanId}'`)).toBe('t')
    } finally {
      // Whatever happens, the next host walks freely (the switch lives in the process that goes away).
      restartHost({ reset: false, kill })
    }

    // The scan that was cut short is the one that finishes, and every file is there once.
    await expect
      .poll(() => scalar(`select state from import.library_scans where id = '${scanId}'`), { message: 'the interrupted scan to finish', timeout: 60_000 })
      .toBe('Completed')
    const seen = await libraryFiles(admin, root.id)
    expect(seen).toHaveLength(40)
    expect(new Set(seen.map((f) => f.path)).size).toBe(40)
    expect(scalar(`select count(*) from import.library_files where root_id = '${root.id}'`)).toBe('40')
    expect(scalar(`select count(*) from import.library_scans where root_id = '${root.id}' and state in ('Queued', 'Running')`)).toBe('0')
  })
}

test('T19 an import cut off between two files finishes as the same import, and what had landed is not landed again', async ({ admin }) => {
  await setIndexer(admin, false)
  await removeTitle(admin, 'Lantern Bay')
  const series = await addTitle(admin, 'Series', 'Lantern Bay', 2020, '80001')
  await targetOf(admin, series.id)
  await admin.put(`/api/monitoring/works/${series.id}/policy`, { mode: 'FirstSeason' })
  let season: string | undefined
  await expect
    .poll(() => (season = sql(`select id from monitoring.monitored_targets where work_id = '${series.id}' and kind = 'Season' and season_number = 1`)[0]?.[0]), {
      message: 'the target of season 1',
      timeout: 30_000,
    })
    .toBeDefined()
  const landed = async () => (await readdir(join(e2eDir, 'library'), { recursive: true })).filter((f) => f.endsWith('.mkv') && f.includes('Lantern Bay'))
  const jobs = () => sql(`select id, state from import.import_jobs where work_id = '${series.id}'`)
  expect(await landed()).toEqual([])

  // The import copies, so that a file which had landed can be told from one landed afterwards, and it stands still after the first.
  await control('POST', '/import/copy-only', { copyOnly: true })
  await control('POST', '/import/stall', { stall: true })
  let first: { path: string; inode: number }
  let job: string
  try {
    await setIndexer(admin, true)
    const pack = (await searchTarget(admin, season!)).find((c) => c.releaseGuid === 'lantern-s01-pack')!
    await admin.post(`/api/decision/evaluations/${pack.evaluationId}/grab`)
    await setIndexer(admin, false)
    await expect
      .poll(async () => (await hostState()).landings.waiting, { message: 'the import to stand still after its first file', timeout: 60_000 })
      .toBe(1)

    // One of three files is in the library folder; the import says it has not finished, and nobody is offered any of it.
    const files = await landed()
    expect(files).toHaveLength(1)
    first = { path: files[0]!, inode: (await stat(join(e2eDir, 'library', files[0]!))).ino }
    expect(jobs()).toHaveLength(1)
    job = jobs()[0]![0]!
    expect(jobs()[0]![1]).not.toBe('Registered')
    expect(await assetsOf(admin, series.id)).toEqual([])
  } finally {
    // Killed, not asked to stop: nothing gets to tidy up. The switches go with the process.
    restartHost({ reset: false, kill: true })
  }

  // The same import finishes with no help, and every episode has one file.
  await expect.poll(() => jobs(), { message: 'the import that was cut off to finish', timeout: 90_000, intervals: [1000] }).toEqual([[job, 'Registered']])
  await waitForQuietQueue(admin)
  const assets = await assetsOf(admin, series.id)
  expect(assets.map((a) => a.state)).toEqual(['Active', 'Active', 'Active'])
  const episodes = sql(`select id from catalog.episodes where work_id = '${series.id}' and season_number = 1`).map((r) => r[0]!)
  expect(assets.flatMap((a) => a.unitIds).sort()).toEqual([...episodes].sort())
  const files = await landed()
  expect(files).toHaveLength(3)
  expect(files).toContain(first.path)
  expect((await stat(join(e2eDir, 'library', first.path))).ino, 'the file that had landed is still that one').toBe(first.inode)

  // And it was enough: one transfer, which this process never had to ask the engine for, and one attempt at the goals it met.
  expect(scalar(`select count(*) from downloads.download_tasks where work_id = '${series.id}'`)).toBe('1')
  expect(await addsOf('lantern-s01-pack')).toBe(0)
  const asked = askedFor(series.id)
  expect(new Set(asked.goals.map(([, state]) => state))).toEqual(new Set(['Available']))
  expect(asked).toMatchObject({ attempts: '1', imports: '1' })
  await removeTitle(admin, 'Lantern Bay')
})

test('T19 an import interrupted by a restart gives one file, seeding goes on as the same transfer, and a staged file that is lost is not fetched again', async ({
  admin,
}) => {
  test.slow()
  await setIndexer(admin, false)
  await removeTitle(admin, 'Aurora Harbor')
  await control('POST', '/engine/hold', { hold: true })
  const work = await addTitle(admin, 'Movie', 'Aurora Harbor', 2019, '90001')
  const target = await targetOf(admin, work.id)
  await setIndexer(admin, true)
  // The best one there is, so that a search which is due later has nothing better to find.
  const wanted = (await searchTarget(admin, target.id)).find((c) => c.releaseGuid === 'aurora-2160')!
  await admin.post(`/api/decision/evaluations/${wanted.evaluationId}/grab`)
  await setIndexer(admin, false)
  await expect.poll(() => transferOf(work.id)[0]?.[2], { timeout: 30_000 }).toBe('Downloading')

  // The transfer ends and the process goes away at once: the import may be queued, running or not yet asked for.
  await control('POST', '/engine/advance', { fraction: 1, release: 'aurora-2160' })
  await control('POST', '/engine/hold', { hold: false })
  restartHost({ reset: false })
  const asset = await waitForAsset(admin, work.id)
  expect(scalar(`select count(*) from import.import_jobs where work_id = '${work.id}'`)).toBe('1')
  expect((await assetsOf(admin, work.id)).filter((a) => a.state === 'Active')).toHaveLength(1)
  const files = (await readdir(join(e2eDir, 'library'), { recursive: true })).filter((f) => f.endsWith('.mkv') && f.includes('Aurora'))
  expect(files).toHaveLength(1)

  // It seeds, and has given some of it back.
  await expect.poll(() => transferOf(work.id)[0]?.[2], { timeout: 60_000 }).toBe('Seeding')
  await control('POST', '/engine/seeded', { release: 'aurora-2160', uploaded: 4_321, seconds: 765 })
  await lookAtTransfers(admin)
  const seeding = transferOf(work.id)
  expect(seeding).toHaveLength(1)
  const size = (await stat(join(e2eDir, 'fixtures', 'movie-2160-hdr.mkv'))).size
  expect(seeding[0]!.slice(2, 7)).toEqual(['Seeding', '1', String(size), '4321', '765'])
  const asked = askedFor(work.id)

  // The host starts again and the engine still holds it: the same transfer, the same totals, and the engine is asked for nothing.
  restartHost({ reset: false })
  await lookAtTransfers(admin)
  expect(transferOf(work.id)).toEqual(seeding)
  expect(await addsOf('aurora-2160')).toBe(0)

  // Now the engine starts again with nothing in it. It is given this one back once, to seed what is on disk, with what it had counted.
  const stagedFile = join(scalar(`select save_path from downloads.download_tasks where work_id = '${work.id}'`), scalar(
    `select f.path from downloads.torrent_files f join downloads.download_tasks t on t.id = f.download_task_id where t.work_id = '${work.id}'`,
  ))
  const staged = await stat(stagedFile)
  await control('POST', '/engine/forget')
  await lookAtTransfers(admin)
  await lookAtTransfers(admin)
  expect(transferOf(work.id)).toEqual(seeding)
  expect(await addsOf('aurora-2160')).toBe(1)
  // The change time, since writing the same film over itself can leave everything else as it was.
  const after = await stat(stagedFile)
  expect([after.ino, after.ctimeMs], 'nothing was written to the staged file').toEqual([staged.ino, staged.ctimeMs])

  // The staged file is lost, and the engine starts again empty once more. There is nothing to seed, so the transfer ends and says why;
  // with an indexer that has the film, and every search that would have been due, nobody goes to fetch it.
  await control('POST', '/engine/lose-payload')
  await control('POST', '/engine/forget')
  await lookAtTransfers(admin)
  await expect.poll(() => transferOf(work.id)[0]?.[2], { message: 'the transfer to end', timeout: 30_000 }).toBe('Removed')
  expect(scalar(`select h.note from downloads.download_history h join downloads.download_tasks t on t.id = h.download_task_id
                 where t.work_id = '${work.id}' and h.trigger = 'SeedingLost'`)).toContain('no longer on disk')
  await setIndexer(admin, true)
  await runSweep()
  await waitForQuietQueue(admin)
  restartHost({ reset: false })
  await runSweep()
  await lookAtTransfers(admin)
  await setIndexer(admin, false)
  expect(askedFor(work.id)).toEqual(asked)
  expect(await addsOf('aurora-2160')).toBe(0)
  await expect(stat(stagedFile), 'the lost file was not written again').rejects.toThrow()

  // The film itself never depended on it: the library's file is there, once, and is still the one offered.
  expect((await stat(join(e2eDir, 'library', files[0]!))).size).toBe(size)
  expect((await assetsOf(admin, work.id)).map((a) => [a.id, a.state])).toEqual([[asset.id, 'Active']])
  await removeTitle(admin, 'Aurora Harbor')
})
