import { Api } from '../support/api'
import { admin, restartHost, scalar } from '../support/env'
import { expect, expectNoHorizontalOverflow, test } from '../support/fixtures'

// T01: start with an empty installation and create the administrator.
// Expected: only one first administrator, setup closes, login survives a reboot.

test('T01 the first administrator is created once, setup closes and the login survives a reboot @mobile', async ({
  page,
  newClient,
  allowConsole,
}) => {
  // Stopping the host cuts the live-updates stream of every open page; that is the reboot, not a defect.
  allowConsole(/api\/realtime\/stream/)

  // A truly empty installation: a fresh database, a fresh process.
  restartHost({ reset: true })

  await page.goto('/')
  await expect(page.getByText('Create the administrator account to begin.')).toBeVisible()
  await expectNoHorizontalOverflow(page)

  // Keyboard only: the username field has the focus when the page opens, Tab moves to the password,
  // Enter submits.
  await expect(page.getByLabel('Username')).toBeFocused()
  await page.keyboard.type(admin.username)
  await page.keyboard.press('Tab')
  await expect(page.getByLabel('Password')).toBeFocused()
  await page.keyboard.type(admin.password)
  await page.keyboard.press('Enter')

  await expect(page.getByRole('heading', { name: 'Your library is empty' })).toBeVisible()
  await expectNoHorizontalOverflow(page)

  // Persisted: exactly one account, it is the administrator, and the password is not stored as typed.
  expect(scalar('select count(*) from identity.users')).toBe('1')
  expect(scalar(`select role from identity.users where username = '${admin.username}'`)).toBe('Administrator')
  expect(scalar(`select password_hash from identity.users where username = '${admin.username}'`)).not.toContain(
    admin.password,
  )

  // Setup is closed: the route says so and a second attempt is refused and creates nothing.
  const anonymous = new Api()
  const state = await anonymous.request('GET', '/api/identity/setup-required')
  expect(state.json).toEqual({ setupRequired: false })
  const second = await anonymous.request('POST', '/api/identity/setup', {
    username: 'intruder-' + Date.now(),
    password: 'a-different-secret-1',
  })
  expect(second.status).toBeGreaterThanOrEqual(400)
  expect(scalar('select count(*) from identity.users')).toBe('1')

  // A stranger who opens the product now meets the sign-in, not a second chance to become administrator.
  const stranger = await newClient()
  await stranger.page.goto('/')
  await expect(stranger.page.getByText('Sign in to your library.')).toBeVisible()
  await expect(stranger.page.getByText('Create the administrator account')).toHaveCount(0)

  // The reboot: the process goes away and comes back on the same database.
  restartHost({ reset: false })

  // The page that was signed in before is still signed in after a reload...
  await page.reload()
  await expect(page.getByRole('heading', { name: 'Your library is empty' })).toBeVisible()

  // ...and the credentials still work from a clean browser.
  const returning = await newClient()
  await returning.page.goto('/')
  await returning.page.getByLabel('Username').fill(admin.username)
  await returning.page.getByLabel('Password').fill(admin.password)
  await returning.page.getByRole('button', { name: 'Sign in' }).click()
  await expect(returning.page.getByRole('heading', { name: 'Your library is empty' })).toBeVisible()
  expect(scalar('select count(*) from identity.users')).toBe('1')
})
