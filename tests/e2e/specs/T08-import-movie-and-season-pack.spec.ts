import { control } from '../support/api'
import { restartHost, scalar, sql } from '../support/env'
import { expect, openSignedIn, test } from '../support/fixtures'
import { addTitle, assetsOf, ensureMovie, removeTitle, searchTarget, setIndexer, targetOf, waitForAsset } from '../support/world'

// T08: import a movie and a season pack, interrupted once.
// Expected: each expected unit is playable exactly once, and no partial asset is exposed.

test('T08 a film and a season pack are imported across a restart, each unit has exactly one playable file and none is exposed half done', async ({
  page,
  admin,
  allowConsole,
}) => {
  allowConsole(/api\/realtime\/stream/)
  allowConsole(/ERR_CONNECTION_REFUSED|Connection refused/)
  await setIndexer(admin, false)
  await removeTitle(admin, 'Aurora Harbor')
  await removeTitle(admin, 'Lantern Bay')

  // The film goes through the whole pipeline once.
  const movie = await ensureMovie(admin, 'Aurora Harbor', 2019, '90001', 'aurora-1080')
  expect((await assetsOf(admin, movie.work.id)).filter((a) => a.state === 'Active')).toHaveLength(1)

  // The series is watched for its first season; the engine is told to stand still.
  await control('POST', '/engine/hold', { hold: true })
  const series = await addTitle(admin, 'Series', 'Lantern Bay', 2020, '80001')
  await targetOf(admin, series.id)
  await admin.put(`/api/monitoring/works/${series.id}/policy`, { mode: 'FirstSeason' })
  let seasonTarget: string | undefined
  await expect
    .poll(() => (seasonTarget = sql(`select id from monitoring.monitored_targets where work_id = '${series.id}' and kind = 'Season' and season_number = 1`)[0]?.[0]), {
      message: 'the target of season 1',
      timeout: 30_000,
    })
    .toBeDefined()
  await setIndexer(admin, true)
  const candidates = await searchTarget(admin, seasonTarget!)
  const pack = candidates.find((c) => c.releaseGuid === 'lantern-s01-pack')
  expect(pack, 'the season pack among the releases').toBeDefined()
  await admin.post(`/api/decision/evaluations/${pack!.evaluationId}/grab`)
  await setIndexer(admin, false)

  // Half transferred: nothing of the series is a file in the library yet.
  await expect
    .poll(async () => (await admin.get<{ name: string; state: string }[]>('/api/downloads/')).find((t) => t.name.startsWith('Lantern.Bay.S01.'))?.state, { timeout: 30_000 })
    .toBe('Downloading')
  await control('POST', '/engine/advance', { fraction: 0.5 })
  expect(await assetsOf(admin, series.id)).toEqual([])

  // The interruption.
  restartHost({ reset: false })
  expect(await assetsOf(admin, series.id)).toEqual([])
  expect(scalar(`select count(*) from downloads.download_tasks where release_guid = 'lantern-s01-pack'`)).toBe('1')

  await control('POST', '/engine/advance', { fraction: 1 })
  await expect
    .poll(async () => (await assetsOf(admin, series.id)).filter((a) => a.state === 'Active').length, { timeout: 120_000, intervals: [1000, 2000] })
    .toBe(3)

  // Every episode of season 1 is covered by exactly one active file; no other state is shown to a viewer.
  const episodes = sql(`select id from catalog.episodes where work_id = '${series.id}' and season_number = 1 order by number`).map((r) => r[0]!)
  expect(episodes).toHaveLength(3)
  const assets = await assetsOf(admin, series.id)
  expect(assets.map((a) => a.state)).toEqual(['Active', 'Active', 'Active'])
  for (const episode of episodes) expect(assets.filter((a) => a.unitIds.includes(episode))).toHaveLength(1)
  expect(new Set(assets.flatMap((a) => a.unitIds)).size).toBe(assets.flatMap((a) => a.unitIds).length)
  expect(scalar(`select count(*) from import.import_jobs where work_id = '${series.id}'`)).toBe('1')
  expect(scalar(`select count(*) from downloads.download_tasks where release_guid = 'lantern-s01-pack'`)).toBe('1')
  expect((await assetsOf(admin, movie.work.id)).filter((a) => a.state === 'Active')).toHaveLength(1)
  await control('POST', '/engine/hold', { hold: false })

  // And one of them plays.
  const second = assets.find((a) => a.unitIds.includes(episodes[1]!))!
  await openSignedIn(page, admin.token!, `/watch/${second.id}`)
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  await waitForAsset(admin, series.id, episodes[0]!)
})
