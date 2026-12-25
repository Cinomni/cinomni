import type { Page, Response } from '@playwright/test'
import { Api } from '../support/api'
import { expect, openSignedIn, test } from '../support/fixtures'
import { slotAt, TRACKS, PLACE } from '../support/picture-subtitles'
import { FRAMES_PER_SECOND, lookAtTheScreen, momentShown, pitchOf, watch, type Shown, type TrackName } from '../support/picture'
import { createMember, ensureMovie } from '../support/world'

// T11: change audio, quality, text and picture subtitles.
// Expected: the selected tracks match the visible output, the position is retained and synchronisation is checked.
//
// The film is a small copy of a disc (make-fixtures.sh): every frame has its number written along its top edge, so
// what is on the screen is compared with the moment of the film it belongs to, pixel against pixel, and neither the
// player's clock nor the server's plan is taken at its word. Its picture subtitles are real ones, a Blu-ray's (PGS)
// and a DVD's (VobSub), drawn by support/picture-subtitles.ts, which also says when each is due.

const TICKS = 10_000_000

/** A picture subtitle is part of the frame: two frames is what rounding its times to the film's can cost. */
const PICTURE_TOLERANCE = 2 / FRAMES_PER_SECOND
/** A text subtitle is drawn by the page, which hears where the film is about four times a second. */
const TEXT_TOLERANCE = 0.5

interface Ticket {
  sessionId: string
  method: string
  selection: { audio: number | null; subtitle: number | null }
  resumePositionTicks: number
  media: { quality: string; qualities: { id: string; label?: string }[]; burnedInSubtitle: number | null }
}

const isSession = (r: Response) => r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST'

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

const ENGLISH_PITCH = 440
const SPANISH_PITCH = 880
/** The analyser's own steps are about 6 Hz wide. */
const PITCH_TOLERANCE = 12

/**
 * Opens the film from the start as a viewer who has not seen it and has chosen nothing yet, and waits until it
 * plays. The server draws picture subtitles once it has tested its FFmpeg, which an installation does at every
 * start and the test host leaves to be asked for, as an administrator can.
 */
async function watchTheFilm(page: Page, admin: Api): Promise<{ viewer: Api; opening: Ticket }> {
  const { asset } = await ensureMovie(admin, 'Cobalt Fields', 2018, '90004', 'cobalt-1080')
  await admin.post('/api/playback/hardware/probe', {})
  const member = await createMember(admin, 'tracks')
  const viewer = await Api.login(member.username, member.password)
  const session = page.waitForResponse(isSession)
  await openSignedIn(page, viewer.token!, `/watch/${asset.id}`)
  const opening = (await (await session).json()) as Ticket
  await expect.poll(() => momentShown(page), { message: 'the film to play', timeout: 45_000 }).toBeGreaterThan(0)
  return { viewer, opening }
}

/** The film goes on from where it was: the moment its picture is from says so, not a clock a new stream starts again. */
async function expectToGoOnFrom(page: Page, moment: number): Promise<void> {
  await expect.poll(() => momentShown(page), { message: 'the film to go on', timeout: 60_000 }).toBeGreaterThan(moment - 4)
}

/** Clicks the timeline at a moment of the film, and waits until that part of it is what the picture shows. */
async function goTo(page: Page, seconds: number): Promise<void> {
  // The settings panel stays open after a choice, and Escape is its way out; it does nothing without it.
  await page.keyboard.press('Escape')
  await page.mouse.move(400, 400)
  await page.mouse.move(420, 420)
  const timeline = page.getByRole('slider', { name: 'Seek' })
  const box = (await timeline.boundingBox())!
  const length = Number(await timeline.getAttribute('max'))
  await timeline.click({ position: { x: (box.width * seconds) / length, y: box.height / 2 } })
  await expect
    .poll(async () => Math.abs(((await momentShown(page)) ?? Infinity) - seconds), { message: `the picture at ${seconds} s`, timeout: 60_000 })
    .toBeLessThan(4)
}

/**
 * Stops the film at a moment. What restarts the stream is done from a stop between two lines, because a stream
 * that begins in the middle of a picture subtitle has none until the next line (tests/e2e/README.md).
 */
async function stopAt(page: Page, seconds: number): Promise<number> {
  const video = page.locator('video')
  if (!(await video.evaluate((v: HTMLVideoElement) => v.paused))) await page.keyboard.press('k')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.paused)).toBe(true)
  await goTo(page, seconds)
  return (await momentShown(page))!
}

/** Makes a choice that opens a new stream from where the film was stopped, and lets it play on from there. */
async function change(page: Page, row: 'Audio' | 'Subtitles' | 'Quality', option: RegExp): Promise<Ticket> {
  const session = page.waitForResponse(isSession)
  await choose(page, row, option)
  const ticket = (await (await session).json()) as Ticket
  await expect.poll(() => momentShown(page), { message: 'a picture from the new stream', timeout: 60_000 }).not.toBeNull()
  if (await page.locator('video').evaluate((v: HTMLVideoElement) => v.paused)) await page.keyboard.press('k')
  return ticket
}

/** The value a frame may show: what is due at its moment, or at one within the tolerance of it. */
function around<T>(at: number, due: (at: number) => T, tolerance: number): T[] {
  return [due(at - tolerance), due(at), due(at + tolerance)]
}

/** Every frame shows what is due at the moment of the film it is from. */
function expectOnTime<T>(shown: Shown[], read: (frame: Shown) => T, due: (at: number) => T, tolerance: number): void {
  const wrong = shown.filter((frame) => !around(frame.at, due, tolerance).includes(read(frame)))
  expect(wrong.map((frame) => ({ at: frame.at, shown: read(frame), due: due(frame.at) })), 'frames that show something else').toEqual([])
}

const slotAround = (at: number, track: TrackName) => around(at, (moment) => slotAt(TRACKS[track], moment), PICTURE_TOLERANCE)

function expectNoPictures(shown: Shown[]): void {
  expect(shown.filter((frame) => frame.share.disc > 0 || frame.share.vob > 0)).toEqual([])
}

/** The track's lines are on the picture, each in its place and at its time, seen both coming and going, and nothing else is. */
function expectPictures(shown: Shown[], track: TrackName): void {
  const other: TrackName = track === 'disc' ? 'vob' : 'disc'
  expect(shown.filter((frame) => frame.share[other] > 0), 'frames with the other track on them').toEqual([])
  expectOnTime(shown, (frame) => frame.slots[track][0] ?? null, (at) => slotAt(TRACKS[track], at), PICTURE_TOLERANCE)
  const lit = shown.filter((frame) => frame.slots[track].length > 0)
  expect(lit.length, 'frames with a line on them').toBeGreaterThan(0)
  expect(lit.length, 'frames without one').toBeLessThan(shown.length)
  // As large as it was drawn, less its margin and its frame: a line drawn for a larger canvas and not fitted is not.
  const whole = PLACE.width * PLACE.height
  for (const frame of lit) {
    expect(frame.slots[track], `one line at ${frame.at}`).toHaveLength(1)
    expect(frame.share[track], `the size of the line at ${frame.at}`).toBeGreaterThan(whole * 0.5)
    expect(frame.share[track], `the size of the line at ${frame.at}`).toBeLessThan(whole)
  }
}

test('T11 audio, quality and subtitles follow what was chosen, and the position is kept', async ({ page, admin }) => {
  const { viewer, opening } = await watchTheFilm(page, admin)
  const video = page.locator('video')
  await expect.poll(() => momentShown(page), { message: 'some seconds of playback', timeout: 30_000 }).toBeGreaterThan(5)

  // The sound is the first track's, as heard: an A at 440 Hz.
  expect(Math.abs((await pitchOf(page)) - ENGLISH_PITCH)).toBeLessThan(PITCH_TOLERANCE)

  // Text subtitles switch in place: what is drawn is the chosen language, and the server remembers the choice.
  await choose(page, 'Subtitles', /Spanish/)
  await expect(page.getByText('Un subtitulo sintetico.')).toBeVisible()
  await expect(page.getByText('A synthetic caption.')).toHaveCount(0)
  await choose(page, 'Subtitles', /English/)
  await expect(page.getByText('A synthetic caption.')).toBeVisible()
  await expect(page.getByText('Un subtitulo sintetico.')).toHaveCount(0)
  await expect.poll(async () => (await viewer.get<{ selection: { subtitle: number | null } }>(`/api/playback/sessions/${opening.sessionId}`)).selection.subtitle).toBe(3)
  await choose(page, 'Subtitles', /Off/)
  await expect(page.getByText('A synthetic caption.')).toHaveCount(0)
  await expect.poll(async () => (await viewer.get<{ selection: { subtitle: number | null } }>(`/api/playback/sessions/${opening.sessionId}`)).selection.subtitle).toBeNull()

  // Audio restarts the stream where the viewer is, on the track named.
  const before = (await momentShown(page))!
  const audio = page.waitForResponse(isSession)
  await choose(page, 'Audio', /Spanish/)
  const spanish = (await (await audio).json()) as Ticket
  expect(spanish.selection.audio).toBe(2)
  expect(spanish.sessionId).not.toBe(opening.sessionId)
  // Where the viewer was, give or take the moments the clicks took; neither far back nor ahead.
  expect(Math.abs(spanish.resumePositionTicks / TICKS - before)).toBeLessThanOrEqual(4)
  await expectToGoOnFrom(page, before)
  const stored = await viewer.get<{ selection: { audio: number | null } }>(`/api/playback/sessions/${spanish.sessionId}`)
  expect(stored.selection.audio).toBe(2)
  // And it is the one heard, an octave above the other.
  expect(Math.abs((await pitchOf(page)) - SPANISH_PITCH)).toBeLessThan(PITCH_TOLERANCE)

  // Quality: a lower rung is a converted stream, from the same point.
  // The lowest rung of the ladder is below the 720p picture of the file, so it has to be converted.
  const rung = (q: { id: string }) => Number(q.id.match(/\d+/)?.[0] ?? Infinity)
  const lower = [...spanish.media.qualities].filter((q) => Number.isFinite(rung(q))).sort((a, b) => rung(a) - rung(b))[0]
  // A ladder without a lower rung is a failure of this journey, not a reason to skip the quality leg.
  expect(lower, 'the ladder offers a lower quality than the file').toBeDefined()
  const beforeQuality = (await momentShown(page))!
  const quality = page.waitForResponse(isSession)
  await choose(page, 'Quality', new RegExp(lower!.label ?? lower!.id, 'i'))
  const converted = (await (await quality).json()) as Ticket
  expect(converted.media.quality).toBe(lower!.id)
  expect(converted.method).toBe('Transcode')
  expect(converted.selection.audio).toBe(2)
  expect(Math.abs(converted.resumePositionTicks / TICKS - beforeQuality)).toBeLessThanOrEqual(4)
  await expectToGoOnFrom(page, beforeQuality)
  // The picture that comes out is the smaller one, and the sound is still the one chosen before.
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.videoHeight)).toBe(rung(lower!))
  expect(Math.abs((await pitchOf(page)) - SPANISH_PITCH)).toBeLessThan(PITCH_TOLERANCE)
})

test('T11 a text subtitle comes and goes with the picture it belongs to, after seeking as well', async ({ page, admin }) => {
  await watchTheFilm(page, admin)
  await choose(page, 'Subtitles', /English/)

  // Two lines, 33 to 36 s and 39 to 42 s.
  await goTo(page, 31)
  const shown = await watch(page, 12)
  const due = (at: number) => (at >= 33 && at < 36 ? 'The second caption.' : at >= 39 && at < 42 ? 'The third caption.' : '')
  expectOnTime(shown, (frame) => frame.words, due, TEXT_TOLERANCE)
  expect(new Set(shown.map((frame) => frame.words))).toEqual(new Set(['', 'The second caption.', 'The third caption.']))
  // Text is the page's: nothing is drawn on the film itself.
  expect(shown.every((frame) => frame.share.disc === 0 && frame.share.vob === 0)).toBe(true)

  // Back into the long first line: it is there at once, and nothing of the later ones is.
  await goTo(page, 24)
  expect(new Set((await watch(page, 2)).map((frame) => frame.words))).toEqual(new Set(['A synthetic caption.']))
})

test('T11 a picture subtitle is on the picture when its line is due and only then: once chosen, after seeking either way, and not once it is off', async ({ page, admin }) => {
  test.setTimeout(240_000)
  await watchTheFilm(page, admin)

  // Nobody asked for one yet: a whole line's time goes by and the film is clean.
  expectNoPictures(await watch(page, 7))

  // Chosen: the server has to draw it, so the film goes on in a new stream, from the same place.
  const stopped = await stopAt(page, 12)
  const ticket = await change(page, 'Subtitles', /French/)
  expect(ticket.method).toBe('Transcode')
  expect(ticket.media.burnedInSubtitle).toBe(5)
  const drawn = await watch(page, 7)
  expect(Math.abs(drawn[0]!.at - stopped)).toBeLessThanOrEqual(2)
  expectPictures(drawn, 'disc')

  // The same thing off the screen itself: what a person sees, not what the element holds.
  let screen: Omit<Shown, 'words'> | undefined
  await expect
    .poll(async () => (screen = await lookAtTheScreen(page)).slots.disc.length, { message: 'a line on the screen', timeout: 30_000 })
    .toBe(1)
  expect(slotAround(screen!.at, 'disc')).toContain(screen!.slots.disc[0])

  // Forwards, then back past the place this stream began at, which takes another one.
  await goTo(page, 42)
  expectPictures(await watch(page, 7), 'disc')
  await goTo(page, 6)
  expectPictures(await watch(page, 7), 'disc')

  // Off: a clean film again, from where it was.
  const stoppedAgain = await stopAt(page, 18)
  const off = await change(page, 'Subtitles', /Off/)
  expect(off.media.burnedInSubtitle ?? null).toBeNull()
  const clean = await watch(page, 7)
  expect(Math.abs(clean[0]!.at - stoppedAgain)).toBeLessThanOrEqual(2)
  expectNoPictures(clean)
})

test('T11 one picture subtitle gives way to another, and stays through a change of sound and of quality', async ({ page, admin }) => {
  test.setTimeout(240_000)
  await watchTheFilm(page, admin)

  // Each stop is between two lines of the track that is about to be drawn.
  await stopAt(page, 9)
  const german = await change(page, 'Subtitles', /German/)
  expect(german.media.burnedInSubtitle).toBe(6)
  expectPictures(await watch(page, 7), 'vob')

  await stopAt(page, 24)
  const french = await change(page, 'Subtitles', /French/)
  expect(french.media.burnedInSubtitle).toBe(5)
  expectPictures(await watch(page, 7), 'disc')

  await stopAt(page, 36)
  const spanish = await change(page, 'Audio', /Spanish/)
  expect(spanish.media.burnedInSubtitle).toBe(5)
  expect(spanish.selection.audio).toBe(2)
  expectPictures(await watch(page, 7), 'disc')
  expect(Math.abs((await pitchOf(page)) - SPANISH_PITCH)).toBeLessThan(PITCH_TOLERANCE)

  await stopAt(page, 24)
  const smaller = await change(page, 'Quality', /480p/)
  expect(smaller.media.burnedInSubtitle).toBe(5)
  expect(smaller.selection.audio).toBe(2)
  await expect.poll(() => page.locator('video').evaluate((v: HTMLVideoElement) => v.videoHeight)).toBe(480)
  expectPictures(await watch(page, 7), 'disc')
})
