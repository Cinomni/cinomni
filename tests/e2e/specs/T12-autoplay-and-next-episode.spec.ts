import type { Response } from '@playwright/test'
import { expect, openSignedIn, test } from '../support/fixtures'
import { ensureSeasonOne } from '../support/world'

// T12: complete an episode, cancel autoplay, then choose the next one.
// Expected: cancelling prevents the automatic start, and the next eligible episode starts exactly once.

test('T12 cancelling the countdown keeps the next episode from starting by itself; choosing it starts it exactly once', async ({ page, admin }) => {
  const season = await ensureSeasonOne(admin, 'Lantern Bay', 2020, '80001', 'lantern-s01-pack')
  const [first, second] = season.episodes.map((id) => season.assets.find((a) => a.unitIds.includes(id))!)

  const sessionsFor = (assetId: string) => {
    const started: string[] = []
    page.on('response', (r: Response) => {
      if (r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST' && r.request().postData()?.includes(assetId)) started.push(assetId)
    })
    return started
  }
  const nextStarts = sessionsFor(second!.id)
  // Time on the page can be run forward, so the countdown is waited out by the clock rather than by sleeping.
  await page.clock.install()

  await openSignedIn(page, admin.token!, `/watch/${first!.id}`)
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)

  // The episode is completed: the picture is taken to its last moments and played out.
  await video.evaluate((v: HTMLVideoElement) => {
    v.currentTime = Math.max(0, v.duration - 2)
  })
  const endCard = page.getByRole('region', { name: 'End of playback' })
  await expect(endCard).toBeVisible({ timeout: 30_000 })
  await expect(endCard).toContainText('Up next')
  await expect(endCard).toContainText('S01E02')
  await expect(endCard.getByText(/Starts in \d+ s/)).toBeVisible()
  // How long the countdown is comes from the card itself, so the wait below follows the product's constant.
  const countdown = Number((await endCard.textContent())?.match(/starts in (\d+) seconds/i)?.[1])
  expect(countdown, 'the card says how long the countdown is').toBeGreaterThan(0)

  // Cancelled with the keyboard: the card says so, and nothing starts, however long it is left alone.
  await page.keyboard.press('Escape')
  await expect(endCard.getByText('Automatic start cancelled.')).toBeVisible()
  await page.clock.runFor((countdown + 5) * 1_000)
  await expect(page).toHaveURL(new RegExp(`/watch/${first!.id}`))
  expect(nextStarts).toHaveLength(0)

  // Choosing the next episode by hand starts it, once, even if the button is hit again at once.
  await endCard.getByRole('button', { name: 'Play next episode' }).dblclick()
  await expect(page).toHaveURL(new RegExp(`/watch/${second!.id}`))
  // Its own session first: until then the picture on the page is still the first episode's.
  await expect.poll(() => nextStarts.length, { message: 'a session of the next episode' }).toBeGreaterThan(0)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('S01E02')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  expect(nextStarts).toHaveLength(1)
  await expect(endCard).toHaveCount(0)
})
