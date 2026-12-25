import { defineConfig } from '@playwright/test'

// The journeys drive one real installation (tests/Cinomni.E2E.Host) through a browser. They share its
// database and its filesystem, so there is exactly one worker and nothing runs in parallel; each spec
// removes or reuses what it needs of the titles they share and does not rely on another having run.
//
// Locally $CHROME names the Chromium to use; in CI there is no such variable and the browser that
// `npx playwright install chromium` fetched is used.
const port = process.env.CINOMNI_E2E_PORT ?? '5290'
const baseURL = process.env.CINOMNI_E2E_URL ?? `http://127.0.0.1:${port}`
const executablePath = process.env.CHROME || undefined

const launchOptions = {
  executablePath,
  // The sandbox needs privileges a container does not have; the browser only ever opens this one host.
  args: [...(executablePath ? ['--no-sandbox'] : []), '--autoplay-policy=no-user-gesture-required'],
}

export default defineConfig({
  testDir: './specs',
  globalSetup: './global-setup.ts',
  workers: 1,
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: 0,
  timeout: 120_000,
  expect: { timeout: 20_000 },
  // The HTML report prints what each step typed, so like the trace below it is made only on the machine that ran it.
  reporter: process.env.CI ? [['list']] : [['list'], ['html', { open: 'never' }]],
  outputDir: 'test-results',
  use: {
    baseURL,
    launchOptions,
    // A trace carries the session token and the run's passwords. What CI keeps of a failed run can be downloaded by
    // others, so none is made there; run the journey locally to get one.
    trace: process.env.CI ? 'off' : 'retain-on-failure',
    // Taken by support/fixtures.ts, which covers what is secret on the page first.
    screenshot: 'off',
    actionTimeout: 15_000,
    navigationTimeout: 30_000,
  },
  projects: [
    {
      name: 'desktop',
      use: { viewport: { width: 1366, height: 900 } },
    },
    {
      // The same journeys at the width the product promises to work at. Only the specs that say
      // "@mobile" in their title run here: a journey that has nothing to say about a narrow screen
      // is not repeated for the sake of it.
      name: 'mobile',
      grep: /@mobile/,
      use: { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 2 },
    },
  ],
})
