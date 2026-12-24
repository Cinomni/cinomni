import type { Page } from '@playwright/test'
import { control, type Api } from '../support/api'
import { scalar, sql } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { addsOf, intentOf, runSupervision, runSweep, waitForQuietQueue } from '../support/recovery'
import { removeTitle, setIndexer, targetOf } from '../support/world'

// T04: add one movie twice by external id.
// Expected: one work, the correct year, and repeating it is safe: nothing is looked for or fetched a second time,
// what was chosen for the title stays, and the page says it is there and how to open it.

const TITLE = 'Glass Meridian'
const EXTERNAL_ID = '90002'
/** Its one release in the scripted indexer. */
const RELEASE = 'glass-1080'

/** Everything a second add could have doubled or changed, read from the installation's own tables. */
function whatIsThere(workId: string) {
  return {
    works: sql(`select w.id, w.title, w.year from catalog.external_identifiers e join catalog.works w on w.id = e.work_id
      where e.value = '${EXTERNAL_ID}' and e.kind = 'Movie'`),
    named: scalar(`select count(*) from catalog.works where title = '${TITLE}' and removed_at is null`),
    targets: sql(`select id, mode, monitored from monitoring.monitored_targets where work_id = '${workId}'`),
    goals: sql(`select id, state from acquisition.acquisition_intents where work_id = '${workId}'`),
    transfers: sql(`select id, state from downloads.download_tasks where work_id = '${workId}'`),
  }
}

/** Searches for the title on the Add page, and gives the row it came back in. */
async function searchFor(page: Page) {
  await page.getByLabel('Search by title').fill(TITLE)
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  const row = page.getByRole('main').getByRole('listitem').filter({ hasText: TITLE })
  await expect(row).toHaveCount(1)
  await expect(row).toContainText('2021')
  return row
}

/** Everything that looks for titles on its own has its turn, and whatever that starts has run. */
async function lookAgain(admin: Api): Promise<void> {
  await waitForQuietQueue(admin)
  await runSweep()
  await runSupervision()
  await waitForQuietQueue(admin)
}

test.afterEach(async ({ admin }) => {
  await setIndexer(admin, false)
  await removeTitle(admin, TITLE)
  await control('POST', '/engine/hold', { hold: false })
})

test('T04 a movie added twice is one movie, looked for once, and the second time the page says where it is @mobile', async ({ page, admin, newClient }, testInfo) => {
  await setIndexer(admin, false)
  await removeTitle(admin, TITLE)
  // The transfer stands still once it has begun, so a second one would be there to be seen.
  await control('POST', '/engine/hold', { hold: true })
  await setIndexer(admin, true)
  const addsBefore = await addsOf(RELEASE)

  // Two windows find the title, and both offer to add it.
  const { page: other } = await newClient(testInfo.project.use)
  await openSignedIn(other, admin.token!, '/add')
  const staleRow = await searchFor(other)
  await expect(staleRow.getByRole('button', { name: 'Add' })).toBeVisible()
  await openSignedIn(page, admin.token!, '/add')
  const row = await searchFor(page)

  // The first adds it, with an impatient double click, and is taken to it.
  await row.getByRole('button', { name: 'Add' }).dblclick()
  await expect(page).toHaveURL(/\/works\/[0-9a-f-]+$/)
  await expect(page.getByRole('heading', { name: TITLE })).toBeVisible()
  const workId = page.url().split('/').at(-1)!

  // The regular look for what is missing finds it, without anybody asking: one goal, one transfer.
  await targetOf(admin, workId)
  await expect.poll(async () => (await intentOf(admin, workId)) !== undefined, { message: 'the goal of the title', timeout: 60_000 }).toBe(true)
  await expect
    .poll(
      async () => {
        await runSweep()
        return (await addsOf(RELEASE)) - addsBefore
      },
      { message: 'its transfer', timeout: 90_000, intervals: [4000] },
    )
    .toBe(1)
  await expect.poll(() => whatIsThere(workId).transfers.map(([, state]) => state), { message: 'the transfer under way', timeout: 60_000 }).toEqual(['Downloading'])
  // Then somebody decides it is not to be looked for any more.
  await admin.put(`/api/monitoring/works/${workId}/policy`, { mode: 'None' })
  await waitForQuietQueue(admin)
  const before = whatIsThere(workId)
  expect(before.works).toEqual([[workId, TITLE, '2021']])
  expect(before.named).toBe('1')
  expect(before.targets).toHaveLength(1)
  expect(before.goals).toHaveLength(1)
  expect(before.transfers).toHaveLength(1)

  // The second window still offers to add it. Using that says it is there already, and how to open it.
  await staleRow.getByRole('button', { name: 'Add' }).click()
  await expect(staleRow.getByText('In library')).toBeVisible()
  await expect(staleRow.getByRole('link', { name: 'View' })).toHaveAttribute('href', `/works/${workId}`)
  await expect(staleRow.getByRole('button', { name: 'Add' })).toHaveCount(0)
  await expectNoHorizontalOverflow(other)
  await lookAgain(admin)
  expect(whatIsThere(workId)).toEqual(before)
  expect((await addsOf(RELEASE)) - addsBefore).toBe(1)

  // The same after a reload, which asks everything again; and the link does open it.
  await other.reload()
  const again = await searchFor(other)
  await expect(again.getByText('In library')).toBeVisible()
  await expect(again.getByRole('button', { name: 'Add' })).toHaveCount(0)
  await again.getByRole('link', { name: 'View' }).click()
  await expect(other).toHaveURL(new RegExp(`/works/${workId}$`))
  await expect(other.getByRole('heading', { name: TITLE })).toBeVisible()

  // And for a client that does not look first: the answer is the title that is there, changed in nothing.
  const answer = await admin.post<{ workId: string }>('/api/catalog/works', {
    title: 'Another name for it',
    year: 1999,
    externalIds: [{ provider: 'Tmdb', value: EXTERNAL_ID }],
  })
  expect(answer.workId).toBe(workId)
  await lookAgain(admin)
  expect(whatIsThere(workId)).toEqual(before)
  expect((await addsOf(RELEASE)) - addsBefore).toBe(1)
})

test('T04 a movie added by several people at the same moment is one movie, and nobody gets an error', async ({ admin }) => {
  await setIndexer(admin, false)
  await removeTitle(admin, TITLE)
  const body = { title: TITLE, year: 2021, externalIds: [{ provider: 'Tmdb', value: EXTERNAL_ID }] }
  const answers = await Promise.all(Array.from({ length: 8 }, () => admin.request('POST', '/api/catalog/works', body)))
  expect(answers.map((answer) => answer.status)).toEqual(Array(8).fill(201))
  const ids = new Set(answers.map((answer) => (answer.json as { workId: string }).workId))
  expect(ids.size).toBe(1)
  const [workId] = ids
  await targetOf(admin, workId!)
  await waitForQuietQueue(admin)
  const there = whatIsThere(workId!)
  expect(there.works).toEqual([[workId, TITLE, '2021']])
  expect(there.named).toBe('1')
  expect(there.targets).toHaveLength(1)
})
