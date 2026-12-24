import type { Page } from '@playwright/test'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { ensureMovie } from '../support/world'

// T25: navigate at mobile and desktop widths with touch and keyboard.
// Expected: no clipped controls, focus returns after dialogs, back and reload keep the context.
// The mobile project runs it at 390x844 with touch; the desktop project at 1366x900 with the keyboard.

/** Every visible control lies inside the viewport horizontally: nothing is clipped off the right or left edge. */
async function expectNoClippedControls(page: Page): Promise<void> {
  const clipped = await page.evaluate(() =>
    [...document.querySelectorAll<HTMLElement>('a[href], button, input, select, [role="button"], [role="switch"]')]
      .filter((el) => {
        const box = el.getBoundingClientRect()
        const style = getComputedStyle(el)
        return box.width > 0 && box.height > 0 && style.visibility !== 'hidden' && !el.closest('[aria-hidden="true"], .sr-only')
      })
      // A strip that scrolls sideways inside itself on purpose (the console's section links on a phone) is not clipping.
      .filter((el) => {
        for (let parent = el.parentElement; parent && parent !== document.body; parent = parent.parentElement) {
          const overflowX = getComputedStyle(parent).overflowX
          if ((overflowX === 'auto' || overflowX === 'scroll') && parent.scrollWidth > parent.clientWidth) return false
        }
        return true
      })
      .filter((el) => {
        const box = el.getBoundingClientRect()
        return box.left < -1 || box.right > window.innerWidth + 1
      })
      .map((el) => `${el.tagName.toLowerCase()} "${(el.getAttribute('aria-label') ?? el.textContent ?? '').trim().slice(0, 30)}"`),
  )
  expect(clipped, 'controls outside the viewport').toEqual([])
}

test('T25 pages fit the width, dialogs hand focus back, and back and reload keep where the viewer was @mobile', async ({ page, admin }, testInfo) => {
  const touch = testInfo.project.use.hasTouch === true
  const { work, asset } = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  await openSignedIn(page, admin.token!, '/')

  // No page overflows sideways or clips a control, wherever the viewer goes.
  for (const path of ['/', '/movies', '/series', `/works/${work.id}`, '/requests', '/account', '/history', '/console', '/console/users']) {
    await page.goto(path)
    await expect(page.getByRole('main')).toBeVisible()
    await expectNoHorizontalOverflow(page)
    await expectNoClippedControls(page)
  }

  // Keyboard-only path (the desktop project; the phone project is the touch one).
  if (!touch) {
    // The keyboard gets past the navigation: the first stop is the skip link, and it lands on the page's content.
    await page.goto('/movies')
    // The skip link belongs to the page's layout: Tab is pressed once the page has drawn it, not while it loads.
    await expect(page.getByRole('main')).toBeVisible()
    await expect(page.getByRole('link', { name: 'Skip to main content' })).toBeAttached()
    await page.keyboard.press('Tab')
    const skip = page.getByRole('link', { name: 'Skip to main content' })
    await expect(skip).toBeFocused()
    await expect(skip).toBeVisible()
    await page.keyboard.press('Enter')
    await expect(page).toHaveURL(/#main-content$/)
    await expect(page.locator('#main-content')).toBeFocused()

    // A focused control is drawn as focused (a ring or an outline), not left invisible.
    await page.keyboard.press('Tab')
    const ring = await page.evaluate(() => {
      const style = getComputedStyle(document.activeElement!)
      return { outline: style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0, shadow: style.boxShadow !== 'none' }
    })
    expect(ring.outline || ring.shadow, 'a visible focus indicator').toBe(true)
  }

  // A dialog: opened, dismissed with Escape or with a tap on its own cancel button, and focus is back on the opener.
  const search = page.getByRole('button', { name: /^Search/ }).first()
  if (touch) await search.tap()
  else await search.focus().then(() => page.keyboard.press('Enter'))
  const dialog = page.getByRole('dialog')
  await expect(dialog).toBeVisible()
  await expectNoHorizontalOverflow(page)
  await expectNoClippedControls(page)
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(search).toBeFocused()

  if (!touch) {
    // The search shortcut finds a title and opens it without the mouse.
    await page.goto('/movies')
    await expect(page.getByRole('main')).toBeVisible()
    await page.keyboard.press('Control+k')
    await expect(page.getByRole('combobox', { name: 'Search titles and pages' })).toBeFocused()
    await page.keyboard.type('glass')
    await expect(page.getByRole('option', { name: /Glass Meridian/ }).first()).toBeVisible()
    await page.keyboard.press('Enter')
    await expect(page).toHaveURL(new RegExp(`/works/${work.id}`))

    // The player's controls are reached with Tab as soon as it plays, and bring themselves back once they have faded.
    await page.goto(`/watch/${asset.id}`)
    const video = page.locator('video')
    await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.currentTime > 0 && !v.paused), { timeout: 45_000 }).toBe(true)
    const pause = page.getByRole('button', { name: 'Pause' })
    const tabToPause = async () => {
      // Once round the page at most: the controls, the header and the footer.
      for (let presses = 0; presses < 20; presses++) {
        await page.keyboard.press('Tab')
        if (await pause.evaluate((button) => button === document.activeElement)) return
      }
      throw new Error('Tab never reached the pause button')
    }
    const opacity = () => pause.evaluate((button) => {
      let least = 1
      for (let el: Element | null = button; el; el = el.parentElement) least = Math.min(least, Number(getComputedStyle(el).opacity))
      return least
    })
    await tabToPause()
    await page.evaluate(() => (document.activeElement as HTMLElement).blur())
    await expect.poll(opacity, { message: 'the controls to fade', timeout: 15_000 }).toBe(0)
    await tabToPause()
    await expect.poll(opacity, { message: 'the controls to come back' }).toBe(1)
    await page.keyboard.press('Enter')
    await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.paused)).toBe(true)
  }

  // Context: a filter typed in the library is part of the address, survives going to a title and coming back, and a reload.
  await page.goto('/movies')
  const filter = page.getByLabel('Filter by title')
  await filter.fill('Glass')
  await expect(page).toHaveURL(/[?&]q=Glass/)
  const card = page.getByRole('link', { name: /Glass Meridian/ }).first()
  await expect(card).toBeVisible()
  if (touch) await card.tap()
  else await card.click()
  await expect(page).toHaveURL(new RegExp(`/works/${work.id}`))
  await page.goBack()
  await expect(page).toHaveURL(/[?&]q=Glass/)
  await expect(page.getByLabel('Filter by title')).toHaveValue('Glass')
  await page.reload()
  await expect(page.getByLabel('Filter by title')).toHaveValue('Glass')
  await expect(page.getByRole('link', { name: /Glass Meridian/ }).first()).toBeVisible()

  // A deep link reloaded stays where it is, signed in.
  await page.goto(`/works/${work.id}`)
  await page.reload()
  await expect(page).toHaveURL(new RegExp(`/works/${work.id}`))
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Glass Meridian')
})
