import type { Page } from '@playwright/test'
import { control } from '../support/api'
import { expect, firstPictureAt, noteFirstPicture, openSignedIn, test } from '../support/fixtures'
import { ensureMovie, ensurePilotEpisode } from '../support/world'

// T09: play a movie, an episode and 4K HDR with default limits.
// Expected: planned path and reason visible, first frame or actionable 4K limit, cleanup on close.

interface State {
  transcodeEntries: number
}

const transcodeEntries = async () => (await control<State>('GET', '/state')).transcodeEntries

/**
 * What "it plays" means to the person watching: a decoded picture, decoded sound, and a clock that moves
 * from the beginning. A stream still being made has no end, and a player that takes it for a live
 * broadcast joins it further on; one that cannot carry a codec plays without its picture or its sound.
 */
async function expectToPlayFromTheStart(page: Page): Promise<void> {
  const video = page.locator('video')
  await expect
    .poll(
      () =>
        video.evaluate((v: HTMLVideoElement & { webkitAudioDecodedByteCount?: number; mozHasAudio?: boolean; audioTracks?: { length: number } }) => ({
          playing: v.readyState >= 2 && v.currentTime > 0,
          picture: v.videoWidth > 0,
          // Only Chromium counts the bytes. Firefox and WebKit say whether what they are playing has sound at all.
          sound: (v.webkitAudioDecodedByteCount ?? 0) > 0 || v.mozHasAudio === true || (v.audioTracks?.length ?? 0) > 0,
        })),
      { message: 'a first frame with its sound', timeout: 45_000 },
    )
    .toEqual({ playing: true, picture: true, sound: true })
  expect(await firstPictureAt(page), 'where the picture began').toBeLessThan(1)
}

/**
 * Keeps the stream looking unfinished, as that of a whole film is for minutes. These films are seconds
 * long and complete before the player asks, and what is complete was never the case that went wrong.
 */
async function keepTheStreamGrowing(page: Page): Promise<void> {
  await page.route('**/hls/manifest.m3u8*', async (route) => {
    // Only once several parts exist is the end of the stream far enough from its beginning to tell apart.
    let response = await route.fetch()
    let playlist = await response.text()
    for (let tries = 0; tries < 50 && (playlist.match(/#EXTINF/g) ?? []).length < 5; tries++) {
      await page.waitForTimeout(200)
      response = await route.fetch()
      playlist = await response.text()
    }
    await route.fulfill({ response, body: playlist.replace('#EXT-X-ENDLIST', '') })
  })
}

/** Opens the plan badge, reads the reason, and closes it with Escape, which hands focus back to the badge. */
async function readThePlan(page: Page): Promise<string> {
  const badge = page.getByRole('button', { name: /^Why (DirectPlay|Remux|Transcode|a prepared copy)\?$/ })
  await expect(badge).toBeVisible()
  const method = ((await badge.getAttribute('aria-label')) ?? '').replace(/^Why |\?$/g, '')
  // The controls fade three seconds into a film nobody touches, and what they cover takes the click from then on.
  await page.mouse.move(300, 300)
  await page.mouse.move(320, 320)
  await badge.click()
  await expect(badge).toHaveAttribute('aria-expanded', 'true')
  await expect(page.getByText(`Why ${method}?`, { exact: true }).last()).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(badge).toHaveAttribute('aria-expanded', 'false')
  await expect(badge).toBeFocused()
  return method
}

/** Leaves the player the way a person does, and waits until the page they land on is the title's. */
async function closePlayer(page: Page, titlePattern: RegExp): Promise<void> {
  await page.mouse.move(300, 300)
  await page.mouse.move(320, 320)
  await page.getByRole('link', { name: 'Back' }).click()
  await expect(page).toHaveURL(titlePattern)
}

test('T09 a movie and an episode play with the planned path shown and nothing left behind @mobile', async ({ page, admin }) => {
  const baseline = await transcodeEntries()
  const movie = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const episode = await ensurePilotEpisode(admin, 'Lantern Bay', 2020, '80001', 'lantern-s01e01')

  // The movie, H.264 with Dolby sound in an MKV: picture and sound from the start, and the plan with its
  // reason. Only the sound is converted, so the picture is not.
  await noteFirstPicture(page)
  await keepTheStreamGrowing(page)
  await openSignedIn(page, admin.token!, `/watch/${movie.asset.id}`)
  await expectToPlayFromTheStart(page)
  await page.unroute('**/hls/manifest.m3u8*')
  expect(await readThePlan(page)).toBe('Remux')
  await closePlayer(page, /\/works\/[0-9a-f-]{36}/)

  // The episode: the same, and the header names the episode, not only the series.
  await page.goto(`/watch/${episode.asset.id}`)
  await expectToPlayFromTheStart(page)
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Lantern Bay · S01E01')
  await readThePlan(page)
  await closePlayer(page, /\/series\/[0-9a-f-]{36}/)

  // Closing ended both sessions: nothing the player made on the server is left in the transcode folder.
  await expect.poll(transcodeEntries, { message: 'the transcode folder to return to where it was', timeout: 30_000 }).toBe(baseline)
})

test('T09 a 4K HDR title plays at the default limit or says what limits it and what to change @mobile', async ({ page, admin }) => {
  const baseline = await transcodeEntries()
  const hdr = await ensureMovie(admin, 'Obsidian Tide', 2022, '90003', 'obsidian-2160')

  await noteFirstPicture(page)
  await openSignedIn(page, admin.token!, `/watch/${hdr.asset.id}`)
  const video = page.locator('video')
  const notice = page.getByText(/Playing at \d+p: this 2160p video is converted on the server/)
  // Either the picture plays or the page explains why it plays smaller; a black screen with neither is the failure.
  await expect
    .poll(async () => (await notice.isVisible()) || (await video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0)), {
      message: 'a first frame or the 4K notice',
      timeout: 60_000,
    })
    .toBe(true)
  await readThePlan(page)
  if (await notice.isVisible()) {
    // The administrator is told where the limit is set.
    await expect(page.getByText(/Software encoder maximum resolution/)).toBeVisible()
    await expectToPlayFromTheStart(page)
  }
  await closePlayer(page, /\/works\/[0-9a-f-]{36}/)
  await expect.poll(transcodeEntries, { message: 'the transcode folder to return to where it was', timeout: 30_000 }).toBe(baseline)
})
