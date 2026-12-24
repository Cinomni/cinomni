import type { Page, Response } from '@playwright/test'
import { expect, openSignedIn, test } from '../support/fixtures'
import { ensureMovie } from '../support/world'

// T11: change audio, quality and text subtitles.
// Expected: the selected tracks match the visible output, the position is retained and synchronisation is checked.
// Picture (image) subtitles are not covered: FFmpeg cannot author a bitmap subtitle track from text, so the suite
// has no honest fixture for one. They stay covered below the browser (PlaybackPlannerTests and the encoder tests).

const TICKS = 10_000_000

interface Ticket {
  sessionId: string
  method: string
  selection: { audio: number | null; subtitle: number | null }
  resumePositionTicks: number
  media: { quality: string; qualities: { id: string; label?: string }[] }
}

const isSession = (r: Response) => r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST'
const time = (page: Page) => page.locator('video').evaluate((v: HTMLVideoElement) => v.currentTime)

async function choose(page: Page, row: 'Audio' | 'Subtitles' | 'Quality', option: RegExp): Promise<void> {
  await page.mouse.move(400, 400)
  await page.mouse.move(420, 420)
  const settings = page.getByRole('dialog', { name: 'Playback settings' })
  if (!(await settings.isVisible())) await page.getByRole('button', { name: 'Settings' }).click()
  const rowButton = settings.getByRole('button', { name: new RegExp(`^${row}`) })
  // The panel stays open on the view of the last choice; the way to the others is its back button.
  if (!(await rowButton.isVisible())) await settings.getByRole('button', { name: /^Back from/ }).click()
  await rowButton.click()
  await settings.getByRole('radio', { name: option }).click()
}

test('T11 audio, quality and subtitles follow what was chosen, and the position is kept', async ({ page, admin }) => {
  const { asset } = await ensureMovie(admin, 'Cobalt Fields', 2018, '90004', 'cobalt-1080')

  const first = page.waitForResponse(isSession)
  await openSignedIn(page, admin.token!, `/watch/${asset.id}`)
  const opening = (await (await first).json()) as Ticket
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  await expect.poll(() => time(page), { message: 'some seconds of playback', timeout: 30_000 }).toBeGreaterThan(5)

  // Text subtitles switch in place: what is drawn is the chosen language, and the server remembers the choice.
  await choose(page, 'Subtitles', /Spanish/)
  await expect(page.getByText('Un subtitulo sintetico.')).toBeVisible()
  await expect(page.getByText('A synthetic caption.')).toHaveCount(0)
  await choose(page, 'Subtitles', /English/)
  await expect(page.getByText('A synthetic caption.')).toBeVisible()
  await expect(page.getByText('Un subtitulo sintetico.')).toHaveCount(0)
  await expect.poll(async () => (await admin.get<{ selection: { subtitle: number | null } }>(`/api/playback/sessions/${opening.sessionId}`)).selection.subtitle).toBe(3)
  await choose(page, 'Subtitles', /Off/)
  await expect(page.getByText('A synthetic caption.')).toHaveCount(0)
  await expect.poll(async () => (await admin.get<{ selection: { subtitle: number | null } }>(`/api/playback/sessions/${opening.sessionId}`)).selection.subtitle).toBeNull()

  // Audio restarts the stream where the viewer is, on the track named.
  const before = await time(page)
  const audio = page.waitForResponse(isSession)
  await choose(page, 'Audio', /Spanish/)
  const spanish = (await (await audio).json()) as Ticket
  expect(spanish.selection.audio).toBe(2)
  expect(spanish.sessionId).not.toBe(opening.sessionId)
  // Where the viewer was, give or take the moments the clicks took; neither far back nor ahead.
  expect(Math.abs(spanish.resumePositionTicks / TICKS - before)).toBeLessThanOrEqual(4)
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2), { timeout: 45_000 }).toBe(true)
  await expect.poll(() => time(page), { timeout: 30_000 }).toBeGreaterThan(before - 4)
  const stored = await admin.get<{ selection: { audio: number | null } }>(`/api/playback/sessions/${spanish.sessionId}`)
  expect(stored.selection.audio).toBe(2)

  // Quality: a lower rung is a converted stream, from the same point.
  // The lowest rung of the ladder is below the 720p picture of the file, so it has to be converted.
  const rung = (q: { id: string }) => Number(q.id.match(/\d+/)?.[0] ?? Infinity)
  const lower = [...spanish.media.qualities].filter((q) => Number.isFinite(rung(q))).sort((a, b) => rung(a) - rung(b))[0]
  // A ladder without a lower rung is a failure of this journey, not a reason to skip the quality leg.
  expect(lower, 'the ladder offers a lower quality than the file').toBeDefined()
  const beforeQuality = await time(page)
  const quality = page.waitForResponse(isSession)
  await choose(page, 'Quality', new RegExp(lower!.label ?? lower!.id, 'i'))
  const converted = (await (await quality).json()) as Ticket
  expect(converted.media.quality).toBe(lower!.id)
  expect(converted.method).toBe('Transcode')
  expect(converted.selection.audio).toBe(2)
  expect(Math.abs(converted.resumePositionTicks / TICKS - beforeQuality)).toBeLessThanOrEqual(4)
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 60_000 }).toBe(true)
  await expect.poll(() => time(page), { timeout: 30_000 }).toBeGreaterThan(beforeQuality - 4)
})
