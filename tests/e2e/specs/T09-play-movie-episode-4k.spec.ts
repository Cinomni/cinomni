import type { Page } from '@playwright/test'
import { control } from '../support/api'
import { expect, openSignedIn, test } from '../support/fixtures'
import { ensureMovie, ensurePilotEpisode } from '../support/world'

// T09: play a movie, an episode and 4K HDR with default limits.
// Expected: planned path and reason visible, first frame or actionable 4K limit, cleanup on close.

interface State {
  transcodeEntries: number
}

const transcodeEntries = async () => (await control<State>('GET', '/state')).transcodeEntries

/** Waits for a decoded frame and a moving clock: what "it plays" means to the person watching. */
async function expectFirstFrame(page: Page): Promise<void> {
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), {
    message: 'a first frame',
    timeout: 45_000,
  }).toBe(true)
}

/** Opens the plan badge, reads the reason, and closes it with Escape, which hands focus back to the badge. */
async function readThePlan(page: Page): Promise<string> {
  const badge = page.getByRole('button', { name: /^Why (DirectPlay|Remux|Transcode|a prepared copy)\?$/ })
  await expect(badge).toBeVisible()
  const method = ((await badge.getAttribute('aria-label')) ?? '').replace(/^Why |\?$/g, '')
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
  await page.getByRole('link', { name: 'Back' }).click()
  await expect(page).toHaveURL(titlePattern)
}

test('T09 a movie and an episode play with the planned path shown and nothing left behind @mobile', async ({ page, admin }) => {
  const baseline = await transcodeEntries()
  const movie = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const episode = await ensurePilotEpisode(admin, 'Lantern Bay', 2020, '80001', 'lantern-s01e01')

  // The movie: a first frame, and the plan with its reason.
  await openSignedIn(page, admin.token!, `/watch/${movie.asset.id}`)
  await expectFirstFrame(page)
  expect(await readThePlan(page)).toMatch(/^(DirectPlay|Remux|Transcode)$/)
  await closePlayer(page, /\/works\/[0-9a-f-]{36}/)

  // The episode: the same, and the header names the episode, not only the series.
  await page.goto(`/watch/${episode.asset.id}`)
  await expectFirstFrame(page)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Lantern Bay')
  await readThePlan(page)
  await closePlayer(page, /\/series\/[0-9a-f-]{36}/)

  // Closing ended both sessions: nothing the player made on the server is left in the transcode folder.
  await expect.poll(transcodeEntries, { message: 'the transcode folder to return to where it was', timeout: 30_000 }).toBe(baseline)
})

test('T09 a 4K HDR title plays at the default limit or says what limits it and what to change @mobile', async ({ page, admin }) => {
  const baseline = await transcodeEntries()
  const hdr = await ensureMovie(admin, 'Obsidian Tide', 2022, '90003', 'obsidian-2160')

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
    await expectFirstFrame(page)
  }
  await closePlayer(page, /\/works\/[0-9a-f-]{36}/)
  await expect.poll(transcodeEntries, { message: 'the transcode folder to return to where it was', timeout: 30_000 }).toBe(baseline)
})
