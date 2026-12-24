import { rm, readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { control } from '../support/api'
import { e2eDir, restartHost, scalar } from '../support/env'
import { expect, test } from '../support/fixtures'
import {
  addLibraryRoot,
  addTitle,
  assetsOf,
  libraryFiles,
  makeTree,
  removeTitle,
  scanAndWait,
  searchTarget,
  setIndexer,
  targetOf,
  waitForAsset,
} from '../support/world'

// T19: restart the host during a scan and during an import, and with a file missing.
// Expected: seeding the host was responsible for resumes, a missing file is never fetched again, and the work reconciles once.
// (Recreating the torrent sidecar's container needs Docker and belongs to scripts/recovery-drill; here the process that
// goes away is the host, over the same database, and the transfer engine keeps its own state, as the separate process it stands for does.)

interface TaskView {
  id: string
  name: string
  state: string
}

test('T19 a scan interrupted by a restart is finished once, with each file recorded once', async ({ admin }) => {
  // Enough small files that the scan is still reading when the process goes away; the same content under many names.
  const files: Record<string, string> = {}
  for (let i = 1; i <= 40; i++) files[`Reel ${String(i).padStart(2, '0')}.mkv`] = i % 2 ? 'episode-1.mkv' : 'episode-2.mkv'
  const folder = await makeTree('t19-scan', files)
  const root = await addLibraryRoot(admin, 'Interrupted scan', folder)

  await admin.post(`/api/imports/library/roots/${root.id}/scans`)
  restartHost({ reset: false })

  // After the restart a scan completes (the interrupted one is resumed or replaced), and whichever it is, every file is there once.
  await scanAndWait(admin, root.id)
  const seen = await libraryFiles(admin, root.id)
  expect(seen).toHaveLength(40)
  expect(new Set(seen.map((f) => f.path)).size).toBe(40)
  expect(scalar(`select count(*) from import.library_files where root_id = '${root.id}'`)).toBe('40')
  expect(scalar(`select count(*) from import.library_scans where root_id = '${root.id}' and state in ('Queued', 'Running')`)).toBe('0')
})

test('T19 an import interrupted by a restart gives one file per title, the seeding goes on, and a file that goes missing is not fetched again', async ({
  admin,
  allowConsole,
}) => {
  allowConsole(/ERR_CONNECTION_REFUSED/)
  await setIndexer(admin, false)
  await removeTitle(admin, 'Aurora Harbor')
  await control('POST', '/engine/hold', { hold: true })
  const work = await addTitle(admin, 'Movie', 'Aurora Harbor', 2019, '90001')
  const target = await targetOf(admin, work.id)
  await setIndexer(admin, true)
  const wanted = (await searchTarget(admin, target.id)).find((c) => c.releaseGuid === 'aurora-1080')!
  await admin.post(`/api/decision/evaluations/${wanted.evaluationId}/grab`)
  await setIndexer(admin, false)
  const taskOf = async () => (await admin.get<TaskView[]>('/api/downloads/')).filter((t) => t.name.startsWith('Aurora.Harbor.2019.1080p'))
  await expect.poll(async () => (await taskOf())[0]?.state, { timeout: 30_000 }).toBe('Downloading')

  // The transfer ends and the process goes away at once: the import may be queued, running or not yet asked for.
  await control('POST', '/engine/advance', { fraction: 1 })
  await control('POST', '/engine/hold', { hold: false })
  restartHost({ reset: false })

  const asset = await waitForAsset(admin, work.id)
  const tasks = await taskOf()
  expect(tasks).toHaveLength(1)
  expect(scalar(`select count(*) from import.import_jobs where work_id = '${work.id}'`)).toBe('1')
  expect((await assetsOf(admin, work.id)).filter((a) => a.state === 'Active')).toHaveLength(1)
  const files = (await readdir(join(e2eDir, 'library'), { recursive: true })).filter((f) => f.endsWith('.mkv') && f.includes('Aurora'))
  expect(files).toHaveLength(1)

  // The transfer is seeding, and it is still seeding after another restart: the host took it up again, once.
  await expect.poll(async () => (await taskOf())[0]?.state, { timeout: 60_000 }).toBe('Seeding')
  restartHost({ reset: false })
  await expect.poll(async () => (await taskOf())[0]?.state, { timeout: 60_000 }).toBe('Seeding')
  // The engine holds this torrent (and whatever other journeys of the run left in it).
  expect((await control<{ engine: { held: number } }>('GET', '/state')).engine.held).toBeGreaterThanOrEqual(1)

  // The library file is lost from disk. Restarting does not send anybody to fetch it again.
  const downloadsBefore = scalar('select count(*) from downloads.download_tasks')
  const intentsBefore = scalar(`select count(*) from acquisition.acquisition_intents where work_id = '${work.id}'`)
  const libraryFile = files[0]!
  await rm(join(e2eDir, 'library', libraryFile))
  restartHost({ reset: false })
  await expect.poll(async () => (await taskOf())[0]?.state, { timeout: 60_000 }).toBe('Seeding')
  expect(scalar('select count(*) from downloads.download_tasks')).toBe(downloadsBefore)
  expect(scalar(`select count(*) from acquisition.acquisition_intents where work_id = '${work.id}'`)).toBe(intentsBefore)
  expect((await control<{ engine: { adds: number } }>('GET', '/state')).engine.adds).toBeLessThanOrEqual(1)
  expect(asset.workId).toBe(work.id)
  await removeTitle(admin, 'Aurora Harbor')
})
