import { test as base, expect, type Browser, type BrowserContext, type Page, type TestInfo } from '@playwright/test'
import { Api, control } from './api'
import { baseURL, scalar } from './env'

const TOKEN_KEY = 'cinomni.session.token'

/**
 * Whether a console message is one the product is expected to produce. A browser logs every failed
 * request as an error; two kinds are part of normal use and say nothing about a defect:
 *  - the Add page asks "is this title already in the library?" and a 404 is the answer "no";
 *  - a wrong password is a 401 by design (a journey that tries one says so with allowConsole).
 */
const EXPECTED = [/by-external\/.*404|404.*by-external/]

/** Collects what a page logs as an error, so a journey fails on a console error as a user would see it. */
function watch(page: Page, sink: string[]): void {
  page.on('console', (message) => {
    if (message.type() !== 'error') return
    // A stream carries the session in its address, and what is collected here is printed when a journey fails.
    const where = message.location().url.replace(/access_token=[^&]+/, 'access_token=***')
    sink.push(`${message.text()} ${where}`.trim())
  })
  page.on('pageerror', (error) => sink.push(`uncaught: ${error.message}`))
}

export interface Client {
  context: BrowserContext
  page: Page
}

interface Fixtures {
  /** Signed in as this run's administrator, created through the setup route if the installation has none. */
  admin: Api
  /** Lets a journey say that a console message is the expected one (a deliberate wrong password, say). */
  allowConsole: (pattern: RegExp) => void
  /** A separate browser context with its own storage: a second device. Watched like the main page. */
  newClient: (options?: Parameters<Browser['newContext']>[0]) => Promise<Client>
}

export const test = base.extend<Fixtures & { consoleWatch: void }>({
  admin: async ({}, use) => {
    await use(await Api.admin())
  },

  allowConsole: async ({}, use, testInfo) => {
    const allowed = allowedBy(testInfo)
    await use((pattern) => void allowed.push(pattern))
  },

  newClient: async ({ browser, allowConsole: _ }, use, testInfo) => {
    const opened: BrowserContext[] = []
    await use(async (options) => {
      const context = await browser.newContext({ baseURL, ...options })
      opened.push(context)
      const page = await context.newPage()
      watch(page, errorsOf(testInfo))
      return { context, page }
    })
    for (const context of opened) {
      for (const page of context.pages()) await leave(page, testInfo)
      await context.close()
    }
  },

  // Every journey asserts at its end that no page it opened logged a console error.
  consoleWatch: [
    async ({ page, allowConsole: _ }, use, testInfo) => {
      watch(page, errorsOf(testInfo))
      await use()
      await leave(page, testInfo)
      // One that stopped half way may have left the engine standing still, and those after it need it to move.
      if (testInfo.status !== testInfo.expectedStatus) await control('POST', '/engine/hold', { hold: false }).catch(() => undefined)
      const allowed = allowedBy(testInfo)
      const unexpected = errorsOf(testInfo).filter((entry) => !allowed.some((pattern) => pattern.test(entry)))
      expect(unexpected, 'console errors during the journey').toEqual([])
    },
    { auto: true },
  ],
})

/**
 * Leaves the page the way closing a tab does. Playwright ends a page without telling it, so a player still
 * open kept its stream, and one of the account's two slots, for the journeys that came after.
 */
async function leave(page: Page, testInfo: TestInfo): Promise<void> {
  if (page.isClosed()) return
  if (testInfo.status !== testInfo.expectedStatus) await photograph(page, testInfo).catch(() => undefined)
  const asset = /\/watch\/([0-9a-f-]{36})/.exec(page.url())?.[1]
  const open = () => Number(scalar(`select count(*) from playback.playback_sessions where asset_id = '${asset}' and state not in ('Completed', 'Failed')`))
  const before = asset ? open() : 0
  await page.goto('about:blank').catch(() => undefined)
  // The page says that it goes in a request that outlives it, but not the browser context, which is closed next.
  if (before > 0) await expect.poll(open, { timeout: 5_000 }).toBeLessThan(before).catch(() => undefined)
}

/**
 * What a failed journey was looking at. CI keeps it for a week where others can download it, so every field that takes
 * a secret and every secret the page spells out is painted over.
 */
async function photograph(page: Page, testInfo: TestInfo): Promise<void> {
  const path = testInfo.outputPath(`failed-${testInfo.attachments.length + 1}.png`)
  await page.screenshot({
    path,
    timeout: 10_000,
    mask: [page.locator('input[type="password"], input[autocomplete*="password"], input[autocomplete="one-time-code"]'), page.getByTestId('temporary-password')],
  })
  testInfo.attachments.push({ name: 'screenshot', path, contentType: 'image/png' })
}

const allowances = new WeakMap<object, RegExp[]>()
function allowedBy(testInfo: object): RegExp[] {
  let list = allowances.get(testInfo)
  if (!list) allowances.set(testInfo, (list = [...EXPECTED]))
  return list
}

const sinks = new WeakMap<object, string[]>()
function errorsOf(testInfo: object): string[] {
  let sink = sinks.get(testInfo)
  if (!sink) sinks.set(testInfo, (sink = []))
  return sink
}

/**
 * Makes every video of the page note the time, on its own clock, at which it first played. `played` cannot
 * say: Chromium counts it from zero even when the player sought before anything was shown.
 */
export async function noteFirstPicture(page: Page): Promise<void> {
  await page.addInitScript(() => {
    document.addEventListener(
      'playing',
      (event) => {
        const video = event.target as HTMLVideoElement
        video.dataset.firstPicture ??= String(video.currentTime)
      },
      true,
    )
  })
}

/** Where the picture first played, once it has. Needs `noteFirstPicture` before the page is opened. */
export async function firstPictureAt(page: Page): Promise<number> {
  const video = page.locator('video')
  await expect(video).toHaveAttribute('data-first-picture', /./)
  return Number(await video.getAttribute('data-first-picture'))
}

/** Signs a page in by handing it a session the API issued, then opens the path. The sign-in screen is T01's and T16's business. */
export async function openSignedIn(page: Page, token: string, path = '/'): Promise<void> {
  await page.goto('/')
  await page.evaluate(([key, value]) => localStorage.setItem(key!, value!), [TOKEN_KEY, token])
  await page.goto(path)
}

export { expect }

/** No horizontal page scroll: the promise the product makes at 390 px and at every other width. */
export async function expectNoHorizontalOverflow(page: Page): Promise<void> {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
  expect(overflow, 'horizontal overflow in pixels').toBeLessThanOrEqual(0)
}
