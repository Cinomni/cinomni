import { control } from '../support/api'
import { sql } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import {
  advanceClock,
  attentionOf,
  expectAttentionClear,
  hostState,
  intentOf,
  runSweep,
} from '../support/recovery'
import { addTitle, assetsOf, removeTitle, searchTarget, setIndexer, targetOf, waitForAsset } from '../support/world'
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
    // The target is searched again once the failed search has given its cooldown back, which is a queued step of
    // its own: the sweep is asked for until it finds the target due.
    await expect
      .poll(
        async () => {
          await runSweep()
          return (await hostState()).indexerCalls
        },
        { message: 'the sweep to ask the indexer', timeout: 90_000, intervals: [4000] },
      )
      .toBeGreaterThan(calls)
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
  await expect
    .poll(
      async () => {
        await runSweep()
        return (await intentOf(admin, work.id))?.state
      },
      { message: 'the goal to take its release', timeout: 90_000, intervals: [4000] },
    )
    .not.toBe('Searching')
  await waitForAsset(admin, work.id)
  await expect.poll(async () => (await intentOf(admin, work.id))?.state, { timeout: 60_000 }).toBe('Available')
  expect((await healthOf(admin)).consecutiveFailures).toBe(0)
  await expect(panel.getByText('Nothing needs you')).toBeVisible({ timeout: 90_000 })
  await expectAttentionClear(admin)
  expect((await attentionOf(admin)).count).toBe(0)
})

test('T23 a transfer that stops moving is named with what happens next, and one decision from the screens ends in a file that plays @mobile', async ({ page, admin }) => {
  await setIndexer(admin, false)
  await removeTitle(admin, 'Aurora Harbor')
  const work = await addTitle(admin, 'Movie', 'Aurora Harbor', 2019, '90001')
  const target = await targetOf(admin, work.id)
  await control('POST', '/engine/hold', { hold: true })
  await setIndexer(admin, true)
  const first = (await searchTarget(admin, target.id)).find((c) => c.releaseGuid === 'aurora-1080')!
  await admin.post(`/api/decision/evaluations/${first.evaluationId}/grab`)
  await setIndexer(admin, false)

  const taskOf = async () => (await admin.get<{ id: string; name: string; state: string; stalledSince: string | null; givesUpAt: string | null }[]>('/api/downloads/')).find((t) => t.name.startsWith('Aurora.Harbor.2019.1080p'))
  await expect.poll(async () => (await taskOf())?.state, { message: 'the transfer to start', timeout: 30_000 }).toBe('Downloading')
  expect((await taskOf())?.stalledSince).toBeNull()

  // Nothing moves for a while: ten minutes later the product says so.
  await advanceClock(11)
  await expect.poll(async () => (await taskOf())?.stalledSince, { timeout: 30_000 }).not.toBeNull()
  expect((await taskOf())?.givesUpAt).not.toBeNull()

  await openSignedIn(page, admin.token!, '/activity')
  await expect(page.getByText(/Stalled since/)).toBeVisible()
  await expect(page.getByText(/If it does not move before .* it is given up on and another release is looked for/)).toBeVisible()
  await expectNoHorizontalOverflow(page)

  await page.goto('/console')
  const panel = page.getByRole('region', { name: 'Needs attention' })
  const row = panel.getByRole('listitem').filter({ hasText: 'A download is not moving' })
  await expect(row).toContainText('No progress since')
  await expect(row).toContainText('The goal gives up on this release at')

  // The person does not wait: the attempt is called off from the goal's own screen.
  await page.goto('/activity')
  await page.getByRole('button', { name: /Attempts for Aurora Harbor/ }).click()
  const attempts = page.getByRole('dialog', { name: /Attempts — Aurora Harbor/ })
  await attempts.getByRole('button', { name: 'Cancel this attempt' }).click()
  const confirm = page.getByRole('dialog', { name: 'Cancel this attempt' })
  await expect(confirm).toContainText('It costs no attempt and the release can be chosen again.')
  await confirm.getByRole('button', { name: 'Cancel attempt' }).click()
  await expect(confirm).toBeHidden()
  await expect.poll(async () => (await intentOf(admin, work.id))?.state, { timeout: 30_000 }).toBe('Searching')
  await expect.poll(async () => (await taskOf())?.state, { message: 'the called-off transfer to go', timeout: 30_000 }).toBeUndefined()
  await expect(attempts.getByText('Called off by an administrator', { exact: true })).toBeVisible()

  // And another release is chosen from the same place.
  await setIndexer(admin, true)
  await attempts.getByRole('button', { name: 'Choose another release' }).click()
  const search = page.getByRole('dialog', { name: /Search — Aurora Harbor/ })
  await search.getByRole('button', { name: 'Search indexers' }).click()
  const alternative = search.getByRole('listitem').filter({ hasText: 'Aurora.Harbor.2019.720p.HDTV.x264-LOWTIDE' })
  await alternative.getByRole('button', { name: 'Grab' }).click()
  await expect(alternative.getByText('Queued')).toBeVisible()
  await setIndexer(admin, false)
  await control('POST', '/engine/hold', { hold: false })

  const asset = await waitForAsset(admin, work.id)
  await expect.poll(async () => (await intentOf(admin, work.id))?.state, { timeout: 60_000 }).toBe('Available')
  expect((await intentOf(admin, work.id))?.selectedReleaseGuid).toBe('aurora-720')

  // The file plays.
  await openSignedIn(page, admin.token!, `/watch/${asset.id}`)
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)

  // Nothing is left that needs a person.
  await expectAttentionClear(admin)
})

interface ImportRow {
  id: string
  workId: string
  state: string
  reasonCode: string | null
  actions: string[]
}

test('T23 an import that cannot tell what its files are is discarded, then decided, from the Imports screen with the keyboard and with touch @mobile', async ({ page, admin }, testInfo) => {
  const touch = testInfo.project.name === 'mobile'
  await setIndexer(admin, false)
  await removeTitle(admin, 'Lantern Bay')
  const work = await addTitle(admin, 'Series', 'Lantern Bay', 2020, '80001')
  await targetOf(admin, work.id)
  await admin.put(`/api/monitoring/works/${work.id}/policy`, { mode: 'All' })
  let season2: string | undefined
  await expect
    .poll(() => (season2 = sql(`select id from monitoring.monitored_targets where work_id = '${work.id}' and kind = 'Season' and season_number = 2`)[0]?.[0]), { timeout: 30_000 })
    .toBeDefined()

  const grabOdd = async () => {
    await setIndexer(admin, true)
    const pack = (await searchTarget(admin, season2!)).find((c) => c.releaseGuid === 'lantern-s02-odd')!
    await admin.post(`/api/decision/evaluations/${pack.evaluationId}/grab`)
    await setIndexer(admin, false)
  }
  const jobs = async () => (await admin.get<ImportRow[]>('/api/imports/')).filter((j) => j.workId === work.id)

  // The files are named "part-one" and "part-two": nothing says which episodes they are.
  await grabOdd()
  await expect.poll(async () => (await jobs())[0]?.reasonCode, { message: 'the import to stop for a decision', timeout: 60_000 }).toBe('import.nothing_matched')
  expect((await jobs())[0]!.actions).toEqual(expect.arrayContaining(['Retry', 'Rematch', 'Discard']))

  await openSignedIn(page, admin.token!, '/console/imports')
  // The state and what happens next are on the screen without scrolling the table sideways.
  // Newest first: the row of this journey's job, whatever an earlier run of it left below.
  const row = page.getByRole('row').filter({ hasText: 'Odd.Names' }).first()
  await expect(row.getByText('Rejected')).toBeInViewport()
  // A phone scrolls the table inside its card; a desktop shows the last column too.
  if (!touch) await expect(row.getByText('Waiting for you')).toBeInViewport()
  await expectNoHorizontalOverflow(page)

  // Discard, reached by keyboard on the desktop and by touch on the phone.
  const open = row.getByRole('button').first()
  if (touch) await open.tap()
  else {
    await open.focus()
    await page.keyboard.press('Enter')
  }
  const detail = page.getByRole('dialog', { name: 'Import job' })
  await expect(detail.getByText('the file name carries no episode numbering').first()).toBeVisible()
  await expect(detail.getByText('Nothing will happen until somebody decides.')).toBeVisible()
  const discard = detail.getByRole('button', { name: 'Discard', exact: true })
  if (touch) await discard.tap()
  else {
    await discard.focus()
    await page.keyboard.press('Enter')
  }
  const confirm = page.getByRole('dialog', { name: 'Discard this import' })
  await expect(confirm.getByText(/The files stay in the download folder/)).toBeVisible()
  // The keyboard backs out and focus returns to the button that opened it.
  if (!touch) {
    await page.keyboard.press('Escape')
    await expect(confirm).toBeHidden()
    await expect(discard).toBeFocused()
    await page.keyboard.press('Enter')
  } else {
    await confirm.getByRole('button', { name: 'Keep it' }).tap()
    await discard.tap()
  }
  await confirm.getByRole('button', { name: 'Discard import' }).click()
  await expect(confirm).toBeHidden()
  await expect.poll(async () => (await jobs())[0]?.reasonCode, { timeout: 30_000 }).toBe('import.discarded')
  // Discarded with its files kept: the files are still there to be imported by hand, so the decisions stay open.
  expect((await jobs())[0]!.actions).toContain('Rematch')

  // The files were kept, so the person can still say what they are.
  await page.keyboard.press('Escape')
  await page.goto('/console/imports')
  const second = page.getByRole('row').filter({ hasText: 'Odd.Names' }).first()
  await second.getByRole('button').first().click()
  await page.getByRole('dialog', { name: 'Import job' }).getByRole('button', { name: 'Say what the files are' }).click()
  const say = page.getByRole('dialog', { name: 'Say what the files are' })
  await expect(say.getByRole('button', { name: 'Import as chosen' })).toBeDisabled()
  await say.getByLabel('Season for file 0').selectOption('2')
  await say.getByRole('checkbox', { name: /S02E01/ }).check()
  await expectNoHorizontalOverflow(page)
  await say.getByRole('button', { name: 'Import as chosen' }).click()
  await expect(say).toBeHidden()

  // The file the person named is in the library as that episode.
  const episode = sql(`select id from catalog.episodes where work_id = '${work.id}' and season_number = 2 and number = 1`)[0]![0]!
  await expect
    .poll(async () => (await assetsOf(admin, work.id)).filter((a) => a.state === 'Active' && a.unitIds.includes(episode)).length, { timeout: 90_000 })
    .toBe(1)
  await removeTitle(admin, 'Lantern Bay')
})
