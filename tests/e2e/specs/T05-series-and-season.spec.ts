import type { Locator } from '@playwright/test'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { setIndexer, type Work } from '../support/world'

// T05: add a series and select a season.
// Expected: correct units, policy and aired states persist.

test('T05 a series is added with its seasons and episodes, and the chosen season policy persists @mobile', async ({
  page,
  admin,
}) => {
  // Nothing may search or download behind the journey's back: it looks at what the policy decided.
  await setIndexer(admin, false)

  // Independent of leftovers: a series of the same name from another journey is removed first.
  const earlier = (await admin.get<Work[]>('/api/catalog/works')).filter((w) => w.title === 'Lantern Bay')
  for (const work of earlier) await admin.request('DELETE', `/api/catalog/works/${work.id}?deleteFiles=true`)

  await openSignedIn(page, admin.token!, '/add/series')
  await page.getByLabel('Search by title').fill('Lantern')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  const hit = page.getByRole('listitem').filter({ hasText: 'Lantern Bay' })
  await expect(hit).toBeVisible()
  await hit.getByRole('button', { name: 'Add', exact: true }).click()

  // Landed on the series page, with the units the provider described.
  await expect(page).toHaveURL(/\/series\/[0-9a-f-]{36}/)
  const workId = page.url().split('/series/')[1]!
  await expect(page.getByRole('heading', { name: 'Lantern Bay' })).toBeVisible()
  // The header of an accordion is the button that starts with the season's name (the other one is its menu).
  const header = (season: Locator, number: number) => season.getByRole('button', { name: new RegExp(`^Season ${number} `) })
  const season1 = page.locator('section').filter({ has: page.getByRole('button', { name: /^Season 1 / }) })
  const season2 = page.locator('section').filter({ has: page.getByRole('button', { name: /^Season 2 / }) })
  await expect(header(season1, 1)).toContainText('0 of 3 in library')
  await expect(header(season2, 2)).toContainText('0 of 2 in library')

  // Persisted units: two seasons, five episodes, as the provider scripted them.
  const sql = (await import('../support/env')).sql
  expect(sql(`select number, expected_episode_count from catalog.seasons where work_id = '${workId}' order by number`)).toEqual([
    ['1', '3'],
    ['2', '2'],
  ])
  expect(sql(`select season_number, count(*) from catalog.episodes where work_id = '${workId}' group by 1 order by 1`)).toEqual([
    ['1', '3'],
    ['2', '2'],
  ])

  // The policy: only the first season.
  await page.getByLabel('Monitoring').selectOption('FirstSeason')
  await page.getByRole('button', { name: 'Apply', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: /Change monitoring for Lantern Bay/ })
  await expect(dialog).toContainText('First season')
  await dialog.getByRole('button', { name: 'Apply monitoring change' }).click()
  await expect(dialog).toBeHidden()
  await expect(page.getByRole('button', { name: 'Applied' })).toBeVisible()

  // Season 2 is no longer watched; season 1 still is.
  await expect(season1.getByRole('switch', { name: 'Monitor Season 1 and its episodes' })).toBeChecked()
  await expect(season2.getByRole('switch', { name: 'Monitor Season 2 and its episodes' })).not.toBeChecked()

  // Aired states: the episodes that have aired are missing, the one that has not says so.
  await expect(header(season1, 1)).toHaveAttribute('aria-expanded', 'true') // the first season opens by itself
  await expect(season1.getByRole('listitem')).toHaveCount(3)
  await expect(season1.getByRole('listitem').filter({ hasText: 'S01E03' })).toContainText('Missing')
  await header(season2, 2).click()
  await expect(season2.getByRole('listitem').filter({ hasText: 'S02E01' })).toContainText('Missing')
  await expect(season2.getByRole('listitem').filter({ hasText: 'S02E02' })).toContainText('Unaired')
  await expectNoHorizontalOverflow(page)

  // What the server holds says the same: the policy, and which units are watched.
  const monitored = (flag: boolean) =>
    sql(
      `select coalesce(season_number, 0), coalesce(episode_number, 0) from monitoring.monitored_targets
       where work_id = '${workId}' and monitored = ${flag} and kind <> 'Series' order by 1, 2`,
    )
  expect(sql(`select distinct mode from monitoring.monitored_targets where work_id = '${workId}' and kind = 'Series'`)).toEqual([
    ['FirstSeason'],
  ])
  expect(monitored(true).filter(([, episode]) => episode !== '0')).toEqual([
    ['1', '1'],
    ['1', '2'],
    ['1', '3'],
  ])
  expect(monitored(false).filter(([, episode]) => episode !== '0')).toEqual([
    ['2', '1'],
    ['2', '2'],
  ])
  expect(sql(`select published_air_date from monitoring.monitored_targets where work_id = '${workId}' and season_number = 2 and episode_number = 2`)).toEqual([
    ['2098-01-01'],
  ])

  // It all survives a reload: the picker shows the policy that was applied, not the default.
  await page.reload()
  await expect(page.getByLabel('Monitoring')).toHaveValue('FirstSeason')
  await expect(page.getByRole('button', { name: 'Applied' })).toBeVisible()
  await expect(season2.getByRole('switch', { name: 'Monitor Season 2 and its episodes' })).not.toBeChecked()
  await expect(season1.getByRole('switch', { name: 'Monitor Season 1 and its episodes' })).toBeChecked()
})
