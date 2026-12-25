import { stat } from 'node:fs/promises'
import { join } from 'node:path'
import { control } from '../support/api'
import { e2eDir, restartHost, scalar } from '../support/env'
import { expect, openSignedIn, test } from '../support/fixtures'
import { addTitle, removeTitle, searchTarget, setIndexer, targetOf, waitForAsset } from '../support/world'

// T07: acquire a controlled test release and restart the host mid-transfer.
// Expected: one transfer resumes with a recognized checkpoint and correct totals.

interface TaskView {
  id: string
  name: string
  state: string
  progress: number
}

const RELEASE = 'Glass.Meridian.2021.1080p.WEB-DL.DDP5.1.H.264-NORTH'

/** Every transfer of that release on record, those an earlier journey removed included. */
const transfersOnRecord = () => Number(scalar(`select count(*) from downloads.download_tasks where release_guid = 'glass-1080'`))

// Whatever happens here, the next journey needs an engine that moves by itself.
test.afterEach(() => control('POST', '/engine/hold', { hold: false }))

test('T07 a transfer interrupted by a restart continues from its checkpoint, once, with the right totals', async ({ page, admin, allowConsole }) => {
  allowConsole(/api\/realtime\/stream/)
  // The page keeps asking while the host is deliberately down; that is the restart, not a defect.
  allowConsole(/ERR_CONNECTION_REFUSED|Connection refused/)
  await setIndexer(admin, false)
  await removeTitle(admin, 'Glass Meridian')
  await control('POST', '/engine/hold', { hold: true })

  const work = await addTitle(admin, 'Movie', 'Glass Meridian', 2021, '90002')
  const target = await targetOf(admin, work.id)
  await setIndexer(admin, true)
  const earlier = transfersOnRecord()
  const wanted = (await searchTarget(admin, target.id)).find((c) => c.releaseGuid === 'glass-1080')!
  await admin.post(`/api/decision/evaluations/${wanted.evaluationId}/grab`)

  const taskOf = async () => (await admin.get<TaskView[]>('/api/downloads/')).filter((t) => t.name === RELEASE)
  await expect.poll(async () => (await taskOf())[0]?.state, { message: 'the transfer to start', timeout: 30_000 }).toBe('Downloading')

  // Half way: the engine moves only when told to.
  await control('POST', '/engine/advance', { fraction: 0.5 })
  await expect.poll(async () => (await taskOf())[0]?.progress, { timeout: 30_000 }).toBeGreaterThanOrEqual(0.5)
  await openSignedIn(page, admin.token!, '/activity')
  const bar = page.getByRole('progressbar', { name: `${RELEASE} progress` })
  await expect(bar).toHaveAttribute('aria-valuenow', '50', { timeout: 20_000 })

  // A checkpoint is on record before the process goes away: that is what a restart resumes from.
  const before = (await taskOf())[0]!
  await expect
    .poll(() => scalar(`select coalesce(length(resume_data), 0) from downloads.download_tasks where id = '${before.id}'`), {
      message: 'a checkpoint of the transfer',
      timeout: 60_000,
    })
    .not.toBe('0')
  const checkpoint = scalar(`select checkpoint_seq from downloads.download_tasks where id = '${before.id}'`)
  expect(Number(checkpoint)).toBeGreaterThan(0)

  restartHost({ reset: false })

  // One transfer, the same one, still where it was.
  const afterRestart = await taskOf()
  expect(afterRestart).toHaveLength(1)
  expect(afterRestart[0]!.id).toBe(before.id)
  await expect.poll(async () => (await taskOf())[0]?.state, { timeout: 60_000 }).toBe('Downloading')
  expect((await taskOf())[0]!.progress).toBeGreaterThanOrEqual(0.5)
  // The host took it up again from the checkpoint it had stored, not from the release's address: the engine
  // counts the adds of this process, and the one add it saw carried a checkpoint it recognised.
  const state = await control<{ engine: { held: number; hold: boolean; adds: number; resumedAdds: number } }>('GET', '/state')
  expect(state.engine).toMatchObject({ held: 1, hold: true, adds: 1, resumedAdds: 1 })
  expect(Number(scalar(`select checkpoint_seq from downloads.download_tasks where id = '${before.id}'`))).toBeGreaterThanOrEqual(Number(checkpoint))
  expect(transfersOnRecord()).toBe(earlier + 1)

  // Finishing it: the file is imported once and the totals are those of the file.
  await control('POST', '/engine/advance', { fraction: 1 })
  const asset = await waitForAsset(admin, work.id)
  const size = (await stat(join(e2eDir, 'fixtures', 'movie-1080.mkv'))).size
  expect(Number(scalar(`select all_time_download from downloads.download_tasks where id = '${before.id}'`))).toBe(size)
  expect(transfersOnRecord()).toBe(earlier + 1)
  expect((await admin.get<{ id: string }[]>(`/api/library/assets/?workId=${work.id}`)).filter((a) => a.id === asset.id)).toHaveLength(1)
  expect(scalar(`select count(*) from import.import_jobs where work_id = '${work.id}'`)).toBe('1')

  await setIndexer(admin, false)
})
