import { Api } from '../support/api'
import { control } from '../support/api'
import { scalar, sql } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { createMember, removeTitle, setIndexer } from '../support/world'

// T14: submit a request twice as a member.   Expected: no duplicated work or inconsistent quota state.
// T15: approve the request, reload both views.   Expected: exactly one acquisition intent, consistent member status.

test('T14/T15 a request made twice is one request within the quota, and approving it opens one acquisition intent that both views agree on @mobile', async ({
  page,
  admin,
  newClient,
}) => {
  await setIndexer(admin, false)
  await control('POST', '/engine/hold', { hold: true })
  await removeTitle(admin, 'Obsidian Tide')
  // The title the quota refuses must not be in the library, or the refusal would be a different one.
  await removeTitle(admin, 'Aurora Harbor')
  // A request an earlier run (the phone project runs this journey too) left for these titles would stand in the way of the
  // unique live request per title, so they are closed first. That is the journey's own reset, not something the product offers.
  sql("update requests.media_requests set status = 'Rejected' where external_id in ('90001', '90003') and status <> 'Rejected'")
  const member = await createMember(admin, 'asker')
  // One open request at a time, and nothing is approved on its own.
  await admin.put(`/api/identity/users/${member.id}/permissions`, {
    canRequest: true,
    requestsAutoApproved: false,
    openRequestLimit: 1,
  })
  const memberApi = await Api.login(member.username, member.password)
  const mine = () => scalar(`select count(*) from requests.media_requests where requested_by_user_id = '${member.id}'`)

  // T14: the member asks from the Add page, with a double click.
  await openSignedIn(page, memberApi.token!, '/add')
  await page.getByLabel('Search by title').fill('Obsidian')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  const hit = page.getByRole('listitem').filter({ hasText: 'Obsidian Tide' })
  await expect(hit).toBeVisible()
  await hit.getByRole('button', { name: 'Request', exact: true }).dblclick()
  await expect(hit.getByText('Requested', { exact: true })).toBeVisible()
  expect(mine()).toBe('1')

  // Asked once more by another route: the same request comes back, and the quota counts one.
  const again = await memberApi.request('POST', '/api/requests', { title: 'Obsidian Tide', year: 2022, provider: 'tmdb', externalId: '90003', kind: 'Movie' })
  expect(again.status).toBe(200)
  expect((again.json as { alreadyRequested: boolean }).alreadyRequested).toBe(true)
  expect(mine()).toBe('1')

  // A different title is over the limit and says so; nothing was recorded and no work appeared for it.
  const over = await memberApi.request('POST', '/api/requests', { title: 'Aurora Harbor', year: 2019, provider: 'tmdb', externalId: '90001', kind: 'Movie' })
  expect(over.status).toBeGreaterThanOrEqual(400)
  expect((over.json as { error: string }).error).toBe('requests.quota_exceeded')
  expect(mine()).toBe('1')
  expect(scalar(`select count(*) from catalog.works where title = 'Obsidian Tide' and removed_at is null`)).toBe('0')
  expect(scalar(`select status from requests.media_requests where requested_by_user_id = '${member.id}'`)).toBe('Pending')

  // The member's own view says where it stands.
  await page.goto('/requests')
  const memberCard = page.getByRole('listitem').filter({ hasText: 'Obsidian Tide' })
  await expect(memberCard).toHaveCount(1)
  await expect(memberCard).toContainText('Pending')
  await expectNoHorizontalOverflow(page)

  // T15: the administrator approves it, in a second client.
  await setIndexer(admin, true)
  const boss = await newClient({ viewport: { width: 1366, height: 900 } })
  await openSignedIn(boss.page, admin.token!, '/requests')
  const card = boss.page.getByRole('listitem').filter({ hasText: 'Obsidian Tide' }).filter({ hasText: member.username })
  await expect(card).toContainText('Pending')
  await card.getByRole('button', { name: 'Approve' }).click()
  // A decided request leaves the pending list the administrator starts on; it is found under Approved.
  await expect(card).toHaveCount(0)
  const approvedFilter = async () => boss.page.getByRole('group', { name: 'Filter requests by status' }).getByRole('button', { name: 'Approved' }).click()
  await approvedFilter()
  await expect(card).toContainText('Approved')

  await expect.poll(() => scalar(`select status from requests.media_requests where requested_by_user_id = '${member.id}'`)).toBe('Approved')
  // One work, one target, one intent for it.
  await expect.poll(() => scalar(`select count(*) from catalog.works where title = 'Obsidian Tide' and removed_at is null`)).toBe('1')
  const work = scalar(`select id from catalog.works where title = 'Obsidian Tide' and removed_at is null`)
  await expect
    .poll(() => scalar(`select count(*) from acquisition.acquisition_intents where work_id = '${work}'`), { message: 'the acquisition intent', timeout: 60_000 })
    .toBe('1')
  expect(scalar(`select work_id from requests.media_requests where requested_by_user_id = '${member.id}'`)).toBe(work)

  // Both views, reloaded, tell the same story and nothing was started twice.
  await boss.page.reload()
  await expect(card).toHaveCount(0)
  await approvedFilter()
  await expect(card).toContainText('Approved')
  await page.reload()
  await expect(memberCard).toContainText('Approved')
  await expect(memberCard).toContainText('being searched for')
  expect(scalar(`select count(*) from acquisition.acquisition_intents where work_id = '${work}'`)).toBe('1')
  expect(mine()).toBe('1')

  // Approving twice is refused or ignored; the intent stays one.
  const id = scalar(`select id from requests.media_requests where requested_by_user_id = '${member.id}'`)
  await admin.request('POST', `/api/requests/${id}/approve`)
  expect(scalar(`select count(*) from acquisition.acquisition_intents where work_id = '${work}'`)).toBe('1')

  await setIndexer(admin, false)
  await control('POST', '/engine/hold', { hold: false })
  await removeTitle(admin, 'Obsidian Tide')
})
