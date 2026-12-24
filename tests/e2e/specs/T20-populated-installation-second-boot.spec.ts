import { Api, control } from '../support/api'
import { restartHost, scalar } from '../support/env'
import { expect, test } from '../support/fixtures'
import { createMember, ensureMovie, removeTitle } from '../support/world'

// T20 (the part a browser host can show): a populated installation, backed up, then booted twice.
// Expected: settings, progress, accounts, assets and transfer state are the same after the second boot.
// The upgrade itself (an older build's data under a newer image) and the restore into a clean environment (T21) are
// container-level and stay in scripts/recovery-drill and the CI `migrations` job; this host has one build.

const COUNTS = [
  ['accounts', 'select count(*) from identity.users'],
  ['works', 'select count(*) from catalog.works'],
  ['assets', "select count(*) from library.media_assets where state = 'Active'"],
  ['progress', 'select count(*) from playback.playback_progress'],
  ['settings', 'select count(*) from operations.setting'],
  ['transfers', 'select count(*) from downloads.download_tasks'],
  ['intents', 'select count(*) from acquisition.acquisition_intents'],
  ['requests', 'select count(*) from requests.media_requests'],
] as const

// What each row says, not only how many there are: a digest per table over the columns a boot must leave alone.
// (Times that move with use, such as a last login or an update stamp, are left out on purpose.)
const CONTENT = [
  ['accounts', "select md5(coalesce(string_agg(concat_ws('|', id, username, password_hash, is_disabled, role, can_request), ';' order by id), '')) from identity.users"],
  ['assets', "select md5(coalesce(string_agg(concat_ws('|', id, work_id, state, primary_version_id), ';' order by id), '')) from library.media_assets"],
  ['progress', "select md5(coalesce(string_agg(concat_ws('|', user_id, asset_id, position_ticks, duration_ticks, played, play_count), ';' order by user_id, asset_id), '')) from playback.playback_progress"],
  ['settings', "select md5(coalesce(string_agg(concat_ws('|', key, value, fingerprint, version), ';' order by key), '')) from operations.setting"],
  ['transfers', "select md5(coalesce(string_agg(concat_ws('|', id, state, info_hash, content_path, round(progress::numeric, 3), all_time_download), ';' order by id), '')) from downloads.download_tasks"],
] as const

const snapshot = () => ({
  ...Object.fromEntries(COUNTS.map(([name, query]) => [name, scalar(query)])),
  ...Object.fromEntries(CONTENT.map(([name, query]) => [`${name} content`, scalar(query)])),
})

test('T20 a populated installation, backed up first, comes back from two further boots with the same accounts, assets, progress and transfers', async ({ admin }) => {
  // Fetched here and now: the engine has let go of what earlier journeys brought once its seeding was over.
  await removeTitle(admin, 'Glass Meridian')
  const { asset } = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const viewer = await createMember(admin, 't20')
  // A saved position for the viewer, made the way the player makes it.
  const viewerApi = await Api.login(viewer.username, viewer.password)
  const ticket = await viewerApi.post<{ sessionId: string }>('/api/playback/sessions', {
    assetId: asset.id,
    capability: { containers: ['mp4', 'webm'], videoCodecs: ['h264'], audioCodecs: ['aac'], maxHeight: null },
  })
  await viewerApi.post(`/api/playback/sessions/${ticket.sessionId}/progress`, { positionTicks: 120_000_000, durationTicks: 400_000_000, isPaused: true, sequence: 1 })
  await expect.poll(() => scalar(`select count(*) from playback.playback_progress where user_id = '${viewer.id}'`)).toBe('1')
  // The backup that comes first is this one: the count of good runs has to grow past what it was before the request.
  const backups = () => Number(scalar("select count(*) from operations.backup_run where outcome = 'Succeeded'"))
  const backupsBefore = backups()
  await admin.request('POST', '/api/operations/backup')
  await expect.poll(backups, { message: 'a new successful backup', timeout: 120_000 }).toBeGreaterThan(backupsBefore)

  const before = snapshot()
  expect(Number(before.accounts)).toBeGreaterThanOrEqual(2)
  expect(Number(before.assets)).toBeGreaterThanOrEqual(1)
  expect(Number(before.transfers)).toBeGreaterThanOrEqual(1)
  for (const boot of [1, 2]) {
    restartHost({ reset: false })
    expect(snapshot(), `after boot ${boot}`).toEqual(before)
    // Still signed in with the stored session, and the account made before the restarts still works.
    expect((await admin.request('GET', '/api/identity/me')).status).toBe(200)
    expect((await Api.login(viewer.username, viewer.password)).token).toBeTruthy()
  }
  // The engine still holds the one transfer.
  expect((await control<{ engine: { held: number } }>('GET', '/state')).engine.held).toBeGreaterThanOrEqual(1)
})
