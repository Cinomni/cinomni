import { Api } from '../support/api'
import { restartHost, scalar } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { adoptOwnMovie, waitForAsset } from '../support/world'

// T02: interrupt setup, resume and skip acquisition.
// Expected: progress persists, disabled options are explained, local playback remains available.

test('T02 setup progress survives a restart, skipping acquisition is explained, and own media still plays', async ({
  page,
  allowConsole,
}) => {
  allowConsole(/api\/realtime\/stream/)

  restartHost({ reset: true })
  const api = await Api.admin()
  await openSignedIn(page, api.token!, '/console')

  const checklist = page.locator('section', { has: page.getByRole('heading', { name: 'Finish setting up' }) })
  await expect(checklist).toBeVisible()
  const row = (title: string) => checklist.getByRole('listitem').filter({ hasText: title })
  const stepsLeft = async () => Number((await checklist.getByText(/\d+ steps? left/).innerText()).match(/\d+/)![0])

  // Part of the way through: one step is put off for later.
  const before = await stepsLeft()
  await row('Subtitle languages are chosen').getByRole('button', { name: 'Later' }).click()
  await expect(row('Subtitle languages are chosen').getByText('Left for later')).toBeVisible()
  await expect.poll(stepsLeft).toBe(before - 1)
  expect(scalar("select count(*) from operations.setup_decision where step = 'subtitles'")).toBe('1')

  // Interrupted: the process goes away. Coming back, the decision is where it was left.
  restartHost({ reset: false })
  await page.reload()
  await expect(row('Subtitle languages are chosen').getByText('Left for later')).toBeVisible()
  await expect.poll(stepsLeft).toBe(before - 1)

  // Resumed: the decision can be taken back, and is.
  await row('Subtitle languages are chosen').getByRole('button', { name: 'Take up again' }).click()
  await expect(row('Subtitle languages are chosen').getByText('To do')).toBeVisible()
  expect(scalar("select count(*) from operations.setup_decision where step = 'subtitles'")).toBe('0')

  // Skip acquisition altogether.
  await expect(row('An indexer is connected')).toBeVisible()
  await checklist.getByRole('button', { name: 'I only want to play my own media' }).click()
  await expect(checklist.getByText('Playback only: finding and downloading titles is left out of this list.')).toBeVisible()
  // What was still to do for downloading leaves the list; what was already done stays, as done.
  for (const hidden of ['An indexer is connected', 'The download engine is ready', 'Subtitle languages are chosen']) {
    await expect(row(hidden)).toHaveCount(0)
  }
  await expect(row('A quality profile exists').getByText('Done')).toBeVisible()
  await expect(row('Your media is in the library')).toBeVisible()
  await expect(checklist.getByRole('button', { name: 'Add downloading back to the list' })).toBeVisible()
  expect(scalar("select count(*) from operations.setup_decision where step = 'playback_only'")).toBe('1')
  await expectNoHorizontalOverflow(page)

  // The choice is persistent, and the empty library says what this installation does and does not do.
  restartHost({ reset: false })
  await page.goto('/')
  await expect(page.getByText('This installation only plays media you already have')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Add a movie' })).toHaveCount(0)
  await expect(page.getByRole('link', { name: 'Open the setup checklist' })).toBeVisible()

  // Local playback remains available: a film from the household's own folder, no indexer, no engine.
  const asset = await adoptOwnMovie(api, 'Glass Meridian (2021) {tmdb-90002}', 'movie-1080.mkv', 'Glass Meridian')
  await waitForAsset(api, asset.workId)
  await page.goto('/movies')
  await page.getByRole('link', { name: /Glass Meridian/ }).first().click()
  await page.getByRole('link', { name: 'Play' }).first().click()
  await expect(page).toHaveURL(new RegExp(`/watch/${asset.id}`))
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0)).toBe(true)

  // And nothing was downloaded to get there.
  expect(scalar('select count(*) from downloads.download_tasks')).toBe('0')
})
