import { control } from '../support/api'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import {
  advanceClock,
  attentionOf,
  expectAttentionClear,
  hostState,
  intentOf,
  runSweep,
} from '../support/recovery'
import { addTitle, removeTitle, setIndexer, targetOf, waitForAsset } from '../support/world'
import type { Api } from '../support/api'

// T23: inject provider downtime and a stalled release.
// Expected: bounded retries, clear history, working manual recovery.
//
// What the journeys show, in the order a person meets it:
//   1. the metadata provider stops answering: the search says who did not, asks once and changes nothing;
//   2. the indexer stops answering: the search says who did not and why, leaves it alone while it backs off,
//      excludes nothing, and when it comes back the goal finds its release by itself, with nobody pressing anything;
//   3. a transfer stops moving: it is named, with what happens next, and one person's decision from the screens
//      (call the attempt off, choose another release) ends in a file that plays.

const INDEXER = 'E2E Indexer'

/** Waits until the product has nothing queued or running: whatever it was going to retry on its own has been tried. */
async function waitForQuietQueue(api: Api): Promise<void> {
  await expect
    .poll(
      async () => {
        const queue = await api.get<{ outboxPending: number; commandsByState: Record<string, number> }>('/api/operations/queue')
        return queue.outboxPending + (queue.commandsByState.Queued ?? 0) + (queue.commandsByState.Running ?? 0)
      },
      { message: 'the background queue to be idle', timeout: 60_000, intervals: [500, 1000] },
    )
    .toBe(0)
}

test.afterEach(async () => {
  // Whatever a journey broke is mended, so the next one starts from a world that answers.
  await control('POST', '/provider/up')
  await control('POST', '/indexer/unstall')
  await control('POST', '/engine/hold', { hold: false })
})

test('T23 the metadata provider is down: the search says who did not answer, asks once and changes nothing @mobile', async ({ page, admin, allowConsole }) => {
  // The 503 the search is answered with while the provider is down is the point, not a defect.
  allowConsole(/503.*metadata\/search/)
  await control('POST', '/provider/up')
  const worksBefore = (await admin.get<{ id: string }[]>('/api/catalog/works')).map((w) => w.id).sort()
  const before = await hostState()

  await control('POST', '/provider/down')
  await openSignedIn(page, admin.token!, '/add')
  await page.getByLabel('Search by title').fill('Glass Meridian')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()

  // Not "no results": the title may well exist, and the screen says whose answer is missing.
  await expect(page.getByText('A provider did not answer')).toBeVisible()
  await expect(page.getByText(/TMDB did not answer/)).toBeVisible()
  await expect(page.getByText('No results')).toHaveCount(0)
  await expectNoHorizontalOverflow(page)

  // One search, one question to the provider. A day goes by and everything the product queued has run;
  // nothing asked the provider again, and nothing was added or changed.
  expect((await hostState()).providerCalls - before.providerCalls).toBe(1)
  await advanceClock(6 * 60)
  await waitForQuietQueue(admin)
  expect((await hostState()).providerCalls - before.providerCalls).toBe(1)
  expect((await admin.get<{ id: string }[]>('/api/catalog/works')).map((w) => w.id).sort()).toEqual(worksBefore)

  // The provider comes back and the same search, asked again by the person, finds the title.
  await control('POST', '/provider/up')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  await expect(page.getByText('Glass Meridian').first()).toBeVisible()
  await expect(page.getByText('A provider did not answer')).toHaveCount(0)
  expect((await hostState()).providerCalls - before.providerCalls).toBe(2)
})

interface IndexerView {
  id: string
  name: string
  health: { consecutiveFailures: number; degraded: boolean; nextAttemptAt: string | null } | null
}

const healthOf = async (api: Api) => (await api.get<IndexerView[]>('/api/discovery/indexers')).find((i) => i.name === INDEXER)!.health!

test('T23 the indexer stops answering: it is named, left alone while it backs off, nothing is excluded, and the goal goes on by itself when it is back', async ({ page, admin }) => {
  await control('POST', '/indexer/unstall')
  await setIndexer(admin, false)
  await removeTitle(admin, 'Glass Meridian')
  const work = await addTitle(admin, 'Movie', 'Glass Meridian', 2021, '90002')
  const target = await targetOf(admin, work.id)
  await setIndexer(admin, true)
  await control('POST', '/indexer/stall')
  const before = await hostState()

  // The person looks for a release by hand while the indexer hangs.
  await openSignedIn(page, admin.token!, `/works/${work.id}`)
  await page.getByRole('button', { name: 'Find releases' }).click()
  const dialog = page.getByRole('dialog', { name: /Search — Glass Meridian/ })
  await dialog.getByRole('button', { name: 'Search indexers' }).click()
  const note = dialog.getByRole('alert').filter({ hasText: INDEXER })
  await expect(note).toContainText('No indexer could be asked')
  await expect(note).toContainText(`${INDEXER}: did not answer`)
  await expect(dialog.getByText('No releases found')).toBeVisible()
  expect((await hostState()).indexerCalls - before.indexerCalls).toBe(1)

  // Asking again at once does not reach the indexer: it is left out until its wait is over, and the dialog says so.
  await dialog.getByRole('button', { name: 'Search again' }).click()
  await expect(note).toContainText('was left out because it has been failing')
  await expect(note).toContainText('left out until')
  expect((await hostState()).indexerCalls - before.indexerCalls).toBe(1)

  // Nothing was held against the title or the release.
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  expect(await admin.get<unknown[]>(`/api/decision/targets/${target.id}/exclusions`)).toEqual([])
  expect((await healthOf(admin)).consecutiveFailures).toBe(1)

  // The Indexers page says how it has been answering, and when it is asked again.
  await page.goto('/console/indexers')
  await expect(page.getByText('One failed')).toBeVisible()
  await expect(page.getByText(/1 in a row failed/)).toBeVisible()
  await expect(page.getByText(/Searches leave it out until/)).toBeVisible()
  await expectNoHorizontalOverflow(page)

  // Time passes and the sweep looks for the missing title: each look costs one question to the indexer,
  // never more, and the third failure in a row makes it a thing that needs a person.
  for (let round = 0; round < 2; round++) {
    const calls = (await hostState()).indexerCalls
    await advanceClock(round === 0 ? 6 : 11)
    await runSweep()
    await expect.poll(async () => (await hostState()).indexerCalls, { message: 'the sweep to ask the indexer', timeout: 60_000 }).toBeGreaterThan(calls)
    await expect.poll(async () => (await healthOf(admin)).consecutiveFailures, { timeout: 30_000 }).toBe(round + 2)
  }
  expect((await healthOf(admin)).degraded).toBe(true)
  const goal = await intentOf(admin, work.id)
  expect(goal?.state).toBe('Searching')
  expect(await admin.get<unknown[]>(`/api/decision/targets/${target.id}/exclusions`)).toEqual([])

  await page.goto('/console')
  const panel = page.getByRole('region', { name: 'Needs attention' })
  const row = panel.getByRole('listitem').filter({ hasText: `${INDEXER} is not answering` })
  await expect(row).toContainText('3 searches in a row failed')
  await expect(row).toContainText('Searches leave it out until')
  await expect(page.getByRole('link', { name: /Administration, \d+ things? need/ })).toBeVisible()
  await expectNoHorizontalOverflow(page)

  // It comes back. Time passes, the sweep asks again, and the goal takes its release and carries it all the way,
  // while the page stays open and nobody presses anything.
  await control('POST', '/indexer/unstall')
  await advanceClock(40)
  await runSweep()
  await waitForAsset(admin, work.id)
  await expect.poll(async () => (await intentOf(admin, work.id))?.state, { timeout: 60_000 }).toBe('Available')
  expect((await healthOf(admin)).consecutiveFailures).toBe(0)
  await expect(panel.getByText('Nothing needs you')).toBeVisible({ timeout: 90_000 })
  await expectAttentionClear(admin)
  expect((await attentionOf(admin)).count).toBe(0)
})
