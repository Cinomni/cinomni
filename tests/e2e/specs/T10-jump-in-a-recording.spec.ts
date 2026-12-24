import type { Page, Response, TestInfo } from '@playwright/test'
import { expect, openSignedIn, test } from '../support/fixtures'
import { adoptOwnMovie, removeTitle } from '../support/world'

// T10: resume and jump inside a file with no index of its keyframes, a broadcast recording (BUG-011).
// Expected: from the place asked for, the picture is the one of that place, it moves, and its sound is with it.

const TICKS = 10_000_000
const FRAMES_PER_SECOND = 25
/** The fixture has a keyframe every ten seconds, so that is how long a picture stood still before. */
const WATCHED_SECONDS = 11

interface Ticket {
  method: string
  resumePositionTicks: number
  media: { streamOffsetTicks: number; quality: string; qualities: { id: string; label?: string }[] }
}

interface Shown {
  /** When, on the page's clock, in milliseconds. */
  at: number
  /** The stream's own time of the picture, in seconds. */
  time: number
  /** The number the picture carries. */
  picture: number
}

interface Recorded {
  shown: Shown[]
  /** The stream's own time, in seconds, at which each tone began to sound. */
  tones: number[]
  jumping: boolean
}

const isSession = (r: Response) => r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST'

/** Notes every picture the player shows, by the number drawn in it, and every tone it plays. */
async function recordPlayback(page: Page): Promise<void> {
  await page.addInitScript(() => {
    // `jumping`: what is on the screen is still the place that is being left.
    const recorded: { shown: { at: number; time: number; picture: number }[]; tones: number[]; jumping: boolean } = {
      shown: [],
      tones: [],
      jumping: true,
    }
    Object.assign(window, { recorded })
    const arrive = () => {
      if (!recorded.jumping) return
      recorded.jumping = false
      recorded.shown.length = 0
      recorded.tones.length = 0
    }
    document.addEventListener('seeking', arrive, true)
    const canvas = document.createElement('canvas')
    canvas.width = 12
    canvas.height = 1
    const context = canvas.getContext('2d', { willReadFrequently: true })!
    const read = (video: HTMLVideoElement) => {
      context.drawImage(video, 0, 0, (video.videoWidth * 960) / 1280, (video.videoHeight * 160) / 720, 0, 0, 12, 1)
      const pixels = context.getImageData(0, 0, 12, 1).data
      return Array.from({ length: 12 }, (_, digit) => (pixels[digit * 4]! > 128 ? 1 << digit : 0)).reduce((a, b) => a + b, 0)
    }
    const listen = (video: HTMLVideoElement) => {
      const audio = new AudioContext()
      const analyser = audio.createAnalyser()
      analyser.fftSize = 256
      const source = audio.createMediaElementSource(video)
      source.connect(analyser)
      analyser.connect(audio.destination)
      const samples = new Float32Array(analyser.fftSize)
      let lastLoud = Number.POSITIVE_INFINITY
      let lastLook = performance.now()
      window.setInterval(() => {
        analyser.getFloatTimeDomainData(samples)
        const now = performance.now()
        // On a busy machine the page itself can stop for a moment. A tone found right after that began at a time
        // nobody saw, so it says nothing about when it sounded.
        const looked = now - lastLook < 50
        lastLook = now
        if (!samples.some((sample) => Math.abs(sample) > 0.1)) {
          lastLoud = Math.min(lastLoud, now)
          return
        }
        if (looked && now - lastLoud > 200) recorded.tones.push(video.currentTime)
        lastLoud = now
      }, 5)
    }
    document.addEventListener(
      'loadedmetadata',
      (event) => {
        const video = event.target as HTMLVideoElement
        if (video.dataset.recorded) return
        video.dataset.recorded = 'yes'
        arrive()
        listen(video)
        const next = () =>
          video.requestVideoFrameCallback((now, frame) => {
            // Nothing plays while the player waits for the stream to reach the viewer's place and goes there.
            if (!video.paused && !video.seeking) recorded.shown.push({ at: now, time: frame.mediaTime, picture: read(video) })
            next()
          })
        next()
      },
      true,
    )
  })
}

/** From the next jump on, only what is shown after it counts. Returns the time on the page's clock. */
const beforeJump = (page: Page) =>
  page.evaluate(() => {
    ;(window as unknown as { recorded: Recorded }).recorded.jumping = true
    return performance.now()
  })

/** Watches for a little longer than the distance between two keyframes and checks what a viewer saw and heard. */
async function expectMovingPicturesFrom(page: Page, info: TestInfo, what: string, place: number, asked: number, offset: number): Promise<void> {
  const recorded = () => page.evaluate(() => (window as unknown as { recorded: Recorded }).recorded)
  await expect
    .poll(
      async () => {
        const { shown, jumping } = await recorded()
        return jumping ? 0 : (shown.at(-1)?.at ?? 0) - (shown[0]?.at ?? 0)
      },
      { message: `${what}: pictures after the jump`, timeout: 60_000 },
    )
    .toBeGreaterThan(WATCHED_SECONDS * 1000)

  const { shown, tones } = await recorded()
  const seconds = (frame: Shown) => frame.picture / FRAMES_PER_SECOND
  // The place the player says it is at, against the picture it shows there.
  const apart = shown.map((frame) => Math.abs(offset + frame.time - seconds(frame)))
  let still = 0
  let since = shown[0]!
  for (const frame of shown) {
    still = Math.max(still, frame.at - since.at)
    if (frame.picture !== since.picture) since = frame
  }
  const moving = shown.find((frame) => frame.picture !== shown[0]!.picture)!
  // A tone begins with every whole second of the file.
  const late = tones.slice(1).map((time) => offset + time - Math.round(offset + time))
  const worst = late.reduce((a, b) => (Math.abs(b) > Math.abs(a) ? b : a), 0)
  const summary =
    `${what}: asked ${place}, stream from ${offset.toFixed(2)}, first picture ${seconds(shown[0]!).toFixed(2)}, ` +
    `moving after ${((moving.at - asked) / 1000).toFixed(2)} s, longest still ${(still / 1000).toFixed(2)} s, ` +
    `picture and clock ${Math.max(...apart).toFixed(2)} s apart, sound ${worst.toFixed(2)} s off (${late.length} tones)`
  info.annotations.push({ type: 'measured', description: summary })
  console.log(summary)

  expect(Math.abs(seconds(shown[0]!) - place), summary).toBeLessThan(1)
  expect(Math.max(...apart), summary).toBeLessThan(0.15)
  expect(still, summary).toBeLessThan(1_000)
  expect(late.length, summary).toBeGreaterThan(WATCHED_SECONDS - 4)
  expect(Math.abs(worst), summary).toBeLessThan(0.2)
}

// The other journeys find this title as they expect it, also after a failure here. No page of the application is
// open meanwhile: Home would be looking up the film it offers to continue as it is deleted.
test.afterEach(async ({ page, admin }) => {
  await page.goto('about:blank')
  await removeTitle(admin, 'Glass Meridian')
})

test('T10 a jump in a recording shows moving pictures from that place, repackaged and converted', async ({ page, admin }, info) => {
  test.setTimeout(420_000)
  await removeTitle(admin, 'Glass Meridian')
  // A folder nobody has used: a file whose title was removed is ignored when its folder is scanned again.
  const folder = `Glass Meridian (2021) {tmdb-90002} recording ${Date.now()}`
  const asset = await adoptOwnMovie(admin, folder, 'recording.ts', 'Glass Meridian')
  await recordPlayback(page)
  const video = page.locator('video')
  let ticket: Ticket
  const offset = () => ticket.media.streamOffsetTicks / TICKS

  const opened = async (session: Promise<Response>, method: string): Promise<void> => {
    ticket = (await (await session).json()) as Ticket
    expect(ticket.method).toBe(method)
    await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 60_000 }).toBe(true)
  }
  const seek = async (what: string, place: number, restarts: boolean): Promise<void> => {
    const session = restarts ? page.waitForResponse(isSession) : null
    await page.mouse.move(400, 400)
    await page.mouse.move(420, 420)
    const asked = await beforeJump(page)
    await page.getByRole('slider', { name: 'Seek' }).fill(String(place))
    if (session) ticket = (await (await session).json()) as Ticket
    await expectMovingPicturesFrom(page, info, `${ticket.method}, ${what}`, place, asked, offset())
  }
  const jumpAround = async (): Promise<void> => {
    // Inside what is prepared: forwards and backwards.
    await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.seekable.length > 0 && v.seekable.end(0)), { timeout: 90_000 }).toBeGreaterThan(125)
    await seek('forward, prepared', 104, false)
    await seek('backward, prepared', 38, false)

    // Leave some seconds past a keyframe and come back: the stream starts there, without what lies before it.
    await seek('forward again, prepared', 73, false)
    await page.keyboard.press('k')
    const pausedAt = offset() + (await video.evaluate((v: HTMLVideoElement) => v.currentTime))
    await expect
      .poll(async () => (await admin.get<{ positionTicks: number }>(`/api/playback/progress/${asset.id}`)).positionTicks / TICKS)
      .toBeGreaterThan(pausedAt - 1)
    const session = page.waitForResponse(isSession)
    await page.reload()
    ticket = (await (await session).json()) as Ticket
    const saved = ticket.resumePositionTicks / TICKS
    await expectMovingPicturesFrom(page, info, `${ticket.method}, resumed`, saved, 0, offset())
    expect(offset(), 'the stream starts near the place, not at the start of the file').toBeGreaterThan(saved - 11)

    await seek('backward, not prepared', 23, true)
  }

  const opening = page.waitForResponse(isSession)
  await openSignedIn(page, admin.token!, `/watch/${asset.id}?start=0`)
  await opened(opening, 'Remux')
  await jumpAround()

  // The lowest quality on offer is smaller than the picture, so it is a conversion. This device remembers it.
  const lowest = ticket!.media.qualities.filter((q) => /\d/.test(q.id)).at(-1)!
  await page.mouse.move(400, 400)
  await page.getByRole('button', { name: 'Settings' }).click()
  const settings = page.getByRole('dialog', { name: 'Playback settings' })
  await settings.getByRole('button', { name: /^Quality/ }).click()
  await settings.getByRole('radio', { name: new RegExp(lowest.label ?? lowest.id, 'i') }).click()
  const converting = page.waitForResponse(isSession)
  await page.goto(`/watch/${asset.id}?start=0`)
  await opened(converting, 'Transcode')
  await jumpAround()
})
