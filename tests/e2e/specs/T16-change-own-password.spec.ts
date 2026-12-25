import { Api } from '../support/api'
import { keepOutOfTheLog, newSecret, scalar } from '../support/env'
import { expect, openSignedIn, test } from '../support/fixtures'
import { createMember } from '../support/world'

// T16: change own password and start a fresh session.
// Expected: the new secret works, the old one fails, the recovery policy is respected (other sessions end,
// an administrator's reset forces a new choice).

const wrongSecret = /api\/identity\/(password|login)/

test('T16 a member changes their own password: other devices are signed out, the old secret fails and the new one works', async ({
  page,
  admin,
  allowConsole,
}) => {
  // The deliberate wrong passwords below (a wrong current one, a retired one at sign-in) are 401s by design.
  allowConsole(wrongSecret)
  const member = await createMember(admin, 'member')
  const otherDevice = await Api.login(member.username, member.password)
  const thisDevice = await Api.login(member.username, member.password)
  expect((await otherDevice.request('GET', '/api/identity/me')).status).toBe(200)

  await openSignedIn(page, thisDevice.token!, '/account')
  await expect(page.getByRole('heading', { name: 'Password', exact: true })).toBeVisible()

  // A wrong current password is refused with a reason, and nothing else changes.
  const next = newSecret()
  await page.getByLabel('Current password').fill(newSecret())
  await page.getByLabel('New password', { exact: true }).fill(next)
  await page.getByLabel('Confirm new password').fill(next)
  await page.getByRole('button', { name: 'Change password' }).click()
  await expect(page.getByText('Your current password is not correct.')).toBeVisible()
  expect((await otherDevice.request('GET', '/api/identity/me')).status).toBe(200)

  // A typing slip in the confirmation is caught before anything is sent.
  await page.getByLabel('Current password').fill(member.password)
  await page.getByLabel('Confirm new password').fill(newSecret())
  await page.getByRole('button', { name: 'Change password' }).click()
  await expect(page.getByText('The new password and its confirmation do not match.')).toBeVisible()
  expect((await otherDevice.request('GET', '/api/identity/me')).status).toBe(200)

  // The right one changes it, and says what that did.
  await page.getByLabel('Confirm new password').fill(next)
  await page.getByRole('button', { name: 'Change password' }).click()
  await expect(page.getByText('Your password was changed. Any other devices were signed out.')).toBeVisible()

  // This device stays signed in; the other one is out, in the stored state as well as on the wire.
  expect((await thisDevice.request('GET', '/api/identity/me')).status).toBe(200)
  expect((await otherDevice.request('GET', '/api/identity/me')).status).toBe(401)
  await expect
    .poll(() => scalar(`select count(*) from identity.sessions where user_id = '${member.id}' and revoked_at is null`))
    .toBe('1')

  // A fresh session: the old secret is refused, the new one is accepted, through the sign-in screen.
  // The list of devices on this page no longer shows the one that was signed out.
  await expect(page.getByText('This device', { exact: true })).toHaveCount(1)
  await expect(page.getByText('Unknown device')).toHaveCount(1)
  await page.getByTitle('Sign out').click()
  await page.getByLabel('Username').fill(member.username)
  await page.getByLabel('Password').fill(member.password)
  await page.getByRole('button', { name: 'Sign in' }).click()
  await expect(page.getByText('That username and password did not match.')).toBeVisible()
  await page.getByLabel('Password').fill(next)
  await page.getByRole('button', { name: 'Sign in' }).click()
  await expect(page.getByLabel('Password')).toBeHidden()
  expect((await Api.login(member.username, next)).token).toBeTruthy()
})

test('T16 a password an administrator reset must be replaced at the next sign-in, and the temporary one stops working @mobile', async ({
  page,
  admin,
}) => {
  const member = await createMember(admin, 'reset')
  const reset = await admin.post<{ temporaryPassword: string }>(`/api/identity/users/${member.id}/password-reset`, {
    temporaryPassword: null,
  })
  keepOutOfTheLog(reset.temporaryPassword)
  expect(reset.temporaryPassword.length).toBeGreaterThanOrEqual(12)
  expect(scalar(`select must_change_password from identity.users where id = '${member.id}'`)).toBe('t')
  // The secret it had before no longer opens the account.
  await expect(Api.login(member.username, member.password)).rejects.toThrow()

  await page.goto('/')
  await page.getByLabel('Username').fill(member.username)
  await page.getByLabel('Password').fill(reset.temporaryPassword)
  await page.getByRole('button', { name: 'Sign in' }).click()

  // Nothing but the choice is offered until it is made.
  await expect(page.getByRole('heading', { name: 'Choose a new password' })).toBeVisible()
  const chosen = newSecret()
  await page.getByLabel('Password you signed in with').fill(reset.temporaryPassword)
  await page.getByLabel('New password', { exact: true }).fill(chosen)
  await page.getByLabel('Confirm new password').fill(chosen)
  await page.getByRole('button', { name: 'Save and continue' }).click()
  await expect(page.getByRole('heading', { name: 'Choose a new password' })).toBeHidden()

  expect(scalar(`select must_change_password from identity.users where id = '${member.id}'`)).toBe('f')
  await expect(Api.login(member.username, reset.temporaryPassword)).rejects.toThrow()
  expect((await Api.login(member.username, chosen)).token).toBeTruthy()
})
