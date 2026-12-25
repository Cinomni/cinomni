import type { Page } from '@playwright/test'
import { expect, openSignedIn, test } from '../support/fixtures'
import { Api } from '../support/api'
import { advanceClock } from '../support/recovery'
import { createMember, ensureMovie } from '../support/world'

// T10: a viewer whose streams are all in use, on devices of their own (BUG-030).
// Expected: they see which of theirs hold the slots and end one from the device in their hand; a player that
// was only paused is left alone, and one that died gives its slot to the next that needs it.

interface HeldStream {
  sessionId: string
  assetId: string
  isPaused: boolean
  silentSeconds: number
}

const seconds = (page: Page) => page.locator('video').evaluate((v: HTMLVideoElement) => v.currentTime)
const paused = (page: Page) => page.locator('video').evaluate((v: HTMLVideoElement) => v.paused)
const startsOf = (page: Page) => {
  const starts: string[] = []
  page.on('request', (r) => {
    if (r.method() === 'POST' && r.url().endsWith('/api/playback/sessions')) starts.push(r.postData() ?? '')
  })
  return starts
}

async function expectPlaying(page: Page): Promise<void> {
  await expect(page.locator('video')).toBeVisible({ timeout: 30_000 })
  await expect
    .poll(() => page.locator('video').evaluate((v: HTMLVideoElement) => !v.paused && v.readyState >= 2 && v.currentTime > 0), {
      message: 'the film to play',
      timeout: 45_000,
    })
    .toBe(true)
}

/** The browser's process for this page is gone, as when a tab crashes: nothing gets to say goodbye. */
async function crash(page: Page): Promise<void> {
  const crashed = page.waitForEvent('crash')
  const session = await page.context().newCDPSession(page)
  void session.send('Page.crash').catch(() => undefined)
  await crashed
}

test('T10 a viewer frees one of their own streams from another device, and a player that died gives its slot back', async ({
  page: phone,
  admin,
  newClient,
  allowConsole,
}) => {
  // A refusal, and the segments of a stream that has been ended, are what this journey is about.
  allowConsole(/status of (404|409|429).*\/api\/playback\/sessions/)
  const glass = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const cobalt = await ensureMovie(admin, 'Cobalt Fields', 2018, '90004', 'cobalt-1080')
  const viewer = await createMember(admin, 'viewer')
  const other = await createMember(admin, 'neighbour')
  const viewerApi = await Api.login(viewer.username, viewer.password)
  const otherApi = await Api.login(other.username, other.password)
  const held = () => viewerApi.get<HeldStream[]>('/api/playback/streams')

  // Somebody else watches too; the viewer paused one film in the bedroom and left another on in the living room.
  const neighbour = await newClient()
  await openSignedIn(neighbour.page, otherApi.token!, `/watch/${cobalt.asset.id}`)
  await expectPlaying(neighbour.page)
  const bedroom = await newClient()
  const bedroomStarts = startsOf(bedroom.page)
  await openSignedIn(bedroom.page, viewerApi.token!, `/watch/${cobalt.asset.id}`)
  await expectPlaying(bedroom.page)
  await expect.poll(() => seconds(bedroom.page)).toBeGreaterThan(3)
  await bedroom.page.keyboard.press('Space')
  await expect.poll(() => paused(bedroom.page)).toBe(true)
  const pausedAt = await seconds(bedroom.page)
  const livingRoom = await newClient()
  await openSignedIn(livingRoom.page, viewerApi.token!, `/watch/${glass.asset.id}`)
  await expectPlaying(livingRoom.page)

  // The phone is refused, told which streams are this viewer's, and nothing about the neighbour's.
  await openSignedIn(phone, viewerApi.token!, `/watch/${glass.asset.id}`)
  await expect(phone.getByText('No stream is free right now')).toBeVisible()
  const streams = phone.getByRole('region', { name: 'Your streams' }).getByRole('listitem')
  await expect(streams).toHaveCount(2)
  await expect(streams.filter({ hasText: 'Cobalt Fields' })).toContainText('Paused')
  await expect(streams.filter({ hasText: 'Glass Meridian' })).toContainText('Playing')
  expect((await otherApi.get<HeldStream[]>('/api/playback/streams')).length).toBe(1)

  // Ending the living room's plays the film here, and the living room does not take it back.
  await phone.getByRole('button', { name: 'End and play here: Glass Meridian' }).click()
  await expectPlaying(phone)
  await expect(livingRoom.page.getByText('You ended this stream', { exact: true })).toBeVisible({ timeout: 30_000 })
  await livingRoom.page.getByRole('button', { name: 'Retry' }).click()
  await expect(livingRoom.page.getByText('No stream is free right now')).toBeVisible()

  // The phone's browser dies. A minute and a half later the living room gets its slot; the film paused in the
  // bedroom, which has gone on saying that it is there, keeps its own.
  const lost = (await held()).find((s) => s.assetId === glass.asset.id)!
  await crash(phone)
  await advanceClock(1.5)
  await expect
    .poll(async () => (await held()).find((s) => s.assetId === cobalt.asset.id)?.silentSeconds, {
      message: 'the paused player to report again',
      timeout: 20_000,
    })
    .toBeLessThan(15)
  await livingRoom.page.getByRole('button', { name: 'Retry' }).click()
  await expectPlaying(livingRoom.page)
  const now = await held()
  expect(now).toHaveLength(2)
  expect(now.map((s) => s.sessionId)).not.toContain(lost.sessionId)
  const ended = await viewerApi.get<{ session: { endReason: string } }>(`/api/playback/sessions/${lost.sessionId}`)
  expect(ended.session.endReason).toBe('Idle')

  // Ended from elsewhere while it was paused, the bedroom neither says so nor starts by itself; play carries on.
  expect(bedroomStarts).toHaveLength(1)
  await viewerApi.request('DELETE', `/api/playback/streams/${now.find((s) => s.assetId === cobalt.asset.id)!.sessionId}`)
  const told = await bedroom.page.waitForResponse((r) => r.url().endsWith('/progress') && r.status() === 200)
  expect(await told.json()).toEqual({ streamEnded: true })
  await bedroom.page.waitForTimeout(3_000)
  expect(await paused(bedroom.page)).toBe(true)
  expect(bedroomStarts).toHaveLength(1)
  await bedroom.page.keyboard.press('Space')
  await expect.poll(() => bedroomStarts.length).toBe(2)
  await expectPlaying(bedroom.page)
  const again = JSON.parse(bedroomStarts[1]!) as { preferences: { startPositionTicks: number } }
  expect(again.preferences.startPositionTicks / 10_000_000).toBeCloseTo(pausedAt, 0)
  expect(await held()).toHaveLength(2)
})
