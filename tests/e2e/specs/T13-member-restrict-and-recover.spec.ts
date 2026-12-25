import { Api } from '../support/api'
import { scalar } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { keepOutOfTheLog, newSecret } from '../support/env'
import { removeTitle } from '../support/world'

// T13: create and restrict a member, exercise account recovery.
// Expected: only the intended privileges and sessions remain.

test('T13 a member is created and restricted, and recovery leaves only the sessions and privileges that were meant', async ({ page, admin }) => {
  // The title asked for is one the library does not hold, and what is asked for is decided at the end, so nothing is left pending.
  await removeTitle(admin, 'Aurora Harbor')
  const username = `member-${newSecret().slice(0, 6)}`.toLowerCase()
  const password = newSecret()

  await openSignedIn(page, admin.token!, '/console/users')
  const opener = page.getByRole('button', { name: 'Add user' }).first()
  await opener.click()
  const dialog = page.getByRole('dialog', { name: 'Add user' })
  await expect(dialog.getByLabel('Username')).toBeFocused()
  // Dismissed with the keyboard, the dialog gives focus back to the button that opened it, even though its first field took focus.
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(opener).toBeFocused()
  await opener.click()
  await dialog.getByLabel('Username').fill(username)
  await dialog.getByLabel('Password').fill(password)
  await dialog.getByRole('button', { name: 'Add user' }).click()
  await expect(dialog).toBeHidden()
  const row = page.getByRole('listitem').filter({ has: page.getByText(username, { exact: true }) })
  await expect(row).toContainText('Member')
  expect(scalar(`select role from identity.users where username = '${username}'`)).toBe('Member')

  // A member sees the library and nothing of the administration.
  const memberId = scalar(`select id from identity.users where username = '${username}'`)
  const member = await Api.login(username, password)
  expect((await member.request('GET', '/api/catalog/works')).status).toBe(200)
  for (const path of ['/api/identity/users', '/api/downloads/', '/api/discovery/indexers', '/api/requests/pending-count']) {
    expect((await member.request('GET', path)).status, path).toBe(403)
  }
  const ask = (api: Api) =>
    api.request('POST', '/api/requests', { title: 'Aurora Harbor', year: 2019, provider: 'tmdb', externalId: '90001', kind: 'Movie' })
  expect([200, 201]).toContain((await ask(member)).status)

  // Restricted: taking away the right to request is enforced on the next call, with the same session.
  await row.getByLabel('Can request titles').click()
  await expect(row.getByLabel('Can request titles')).not.toBeChecked()
  await expect.poll(async () => (await ask(member)).status).toBe(403)
  expect((await member.request('GET', '/api/catalog/works')).status).toBe(200)
  await expect(row.getByLabel('Can request titles')).not.toBeChecked()

  // Recovery, step one: signed out everywhere. The dialog hands focus back to the button that opened it.
  const signOut = row.getByRole('button', { name: 'Sign out everywhere' })
  await signOut.click()
  const confirm = page.getByRole('dialog', { name: /Sign .*out/i })
  await confirm.getByRole('button', { name: 'Sign out everywhere' }).click()
  await expect(row.getByText(`${username} was signed out everywhere.`)).toBeVisible()
  await expect(signOut).toBeFocused()
  expect((await member.request('GET', '/api/catalog/works')).status).toBe(401)
  expect(scalar(`select count(*) from identity.sessions s join identity.users u on u.id = s.user_id where u.username = '${username}' and s.revoked_at is null`)).toBe('0')

  // Step two: disabled, the account cannot sign in at all; enabled, it can again, with nothing of its restrictions lost.
  await row.getByRole('button', { name: 'Disable' }).click()
  await page.getByRole('dialog', { name: `Disable ${username}?` }).getByRole('button', { name: 'Disable account' }).click()
  await expect(row.getByText('Disabled', { exact: true })).toBeVisible()
  await expect(Api.login(username, password)).rejects.toThrow()
  await row.getByRole('button', { name: 'Enable' }).click()
  await expect(row.getByText('Disabled', { exact: true })).toBeHidden()
  const again = await Api.login(username, password)
  expect((await ask(again)).status).toBe(403)

  // Step three: a temporary password. The old secret and the open session are gone, the temporary one must be replaced.
  await row.getByRole('button', { name: 'Reset password' }).first().click()
  await page.getByRole('dialog').getByRole('button', { name: 'Reset password' }).click()
  const temporary = keepOutOfTheLog((await page.getByTestId('temporary-password').innerText()).trim())
  await page.getByRole('button', { name: 'Done' }).click()
  expect((await again.request('GET', '/api/catalog/works')).status).toBe(401)
  await expect(Api.login(username, password)).rejects.toThrow()
  expect(scalar(`select must_change_password from identity.users where username = '${username}'`)).toBe('t')
  expect((await Api.login(username, temporary)).token).toBeTruthy()
  expect(scalar(`select role from identity.users where username = '${username}'`)).toBe('Member')
  await expectNoHorizontalOverflow(page)

  // Put back: the member's open request is rejected, so it does not stand in the way of another journey asking for the title.
  const open = scalar(`select id from requests.media_requests where requested_by_user_id = '${memberId}' and status = 'Pending'`)
  await admin.post(`/api/requests/${open}/reject`, { reason: 'Journey finished.' })
})
