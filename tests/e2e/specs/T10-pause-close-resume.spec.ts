import { expect, firstPictureAt, noteFirstPicture, openSignedIn, test } from '../support/fixtures'
import { Api } from '../support/api'
import { createMember, ensureMovie } from '../support/world'

// T10: pause, close and resume on a second client.
// Expected: the right viewer and title resume at the saved point within the documented progress interval.

/** The player reports every 10 s while playing and at once on pause (PROGRESS_INTERVAL_MS in VideoStage). */
const PROGRESS_INTERVAL_SECONDS = 10
const TICKS_PER_SECOND = 10_000_000

interface Progress {
  positionTicks: number
  resumable: boolean
}

test('T10 a pause is saved for that viewer and a second device resumes there, while another viewer starts at the beginning', async ({
  page,
  admin,
  newClient,
}) => {
  const { asset, work } = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const viewer = await createMember(admin, 'viewer-a')
  const other = await createMember(admin, 'viewer-b')
  const viewerApi = await Api.login(viewer.username, viewer.password)
  const otherApi = await Api.login(other.username, other.password)

  // Viewer A plays past one report interval, pauses and closes the player.
  await openSignedIn(page, viewerApi.token!, `/watch/${asset.id}`)
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.currentTime), {
    message: 'playback past the first progress interval',
    timeout: 60_000,
  }).toBeGreaterThan(PROGRESS_INTERVAL_SECONDS + 2)
  // The controls fade while the picture plays; moving the pointer brings them back.
  await page.mouse.move(300, 300)
  await page.mouse.move(320, 320)
  await page.getByRole('button', { name: 'Pause' }).click()
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.paused), { message: 'the picture to stop' }).toBe(true)
  const pausedAt = await video.evaluate((v: HTMLVideoElement) => v.currentTime)
  await page.mouse.move(300, 300)
  await page.getByRole('link', { name: 'Back' }).click()
  await expect(page).toHaveURL(/\/works\/[0-9a-f-]{36}/)

  // The server kept the point for this viewer, within the progress interval of where the picture stopped.
  await expect
    .poll(async () => ((await viewerApi.get<Progress | null>(`/api/playback/progress/${asset.id}`))?.positionTicks ?? 0) / TICKS_PER_SECOND, {
      message: 'the saved position to reach the paused point',
      timeout: 15_000,
    })
    .toBeGreaterThan(pausedAt - PROGRESS_INTERVAL_SECONDS)
  const saved = await viewerApi.get<Progress>(`/api/playback/progress/${asset.id}`)
  expect(saved.resumable).toBe(true)
  const savedSeconds = saved.positionTicks / TICKS_PER_SECOND
  expect(savedSeconds).toBeLessThanOrEqual(pausedAt + 1)

  // A second device: a phone-sized client that signs in through the screen as the same viewer.
  const phone = await newClient({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true })
  await noteFirstPicture(phone.page)
  await phone.page.goto('/')
  await phone.page.getByLabel('Username').fill(viewer.username)
  await phone.page.getByLabel('Password').fill(viewer.password)
  await phone.page.getByRole('button', { name: 'Sign in' }).click()
  await expect(phone.page.getByLabel('Password')).toBeHidden()

  const session = phone.page.waitForResponse((r) => r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST')
  await phone.page.goto(`/watch/${asset.id}`)
  const ticket = (await (await session).json()) as { resumePositionTicks: number; media: { streamOffsetTicks: number } }
  expect(ticket.resumePositionTicks / TICKS_PER_SECOND).toBeCloseTo(savedSeconds, 0)
  const phoneVideo = phone.page.locator('video')
  await expect.poll(() => phoneVideo.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  // The first moment it showed was the saved one: not the start of the film on the way there. The stream
  // begins part way into the film, so its own clock is counted from there.
  const streamStart = ticket.media.streamOffsetTicks / TICKS_PER_SECOND
  const firstShown = streamStart + (await firstPictureAt(phone.page))
  expect(Math.abs(firstShown - savedSeconds), `first shown at ${firstShown}, saved at ${savedSeconds}`).toBeLessThan(1)

  // Another viewer has nothing to resume on the same title.
  const none = await otherApi.request('GET', `/api/playback/progress/${asset.id}`)
  expect(none.status).toBe(204)
  expect(await otherApi.get<unknown[]>('/api/playback/in-progress?limit=20')).toEqual([])
  expect((await viewerApi.get<{ workId: string | null }[]>('/api/playback/in-progress?limit=20')).map((p) => p.workId)).toContain(work.id)
})
