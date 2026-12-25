import { readdir, rename } from 'node:fs/promises'
import { join } from 'node:path'
import { scalar } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { addLibraryRoot, assetsOf, hashesOf, libraryFiles, makeTree, removeTitle, scanAndWait, type Work } from '../support/world'

// T03: adopt and rescan a tree of the household's own files.
// Expected: the same logical identities after a rescan, no implicit downloads, original files intact.

const TREE = {
  'Obsidian Tide (2022) {tmdb-90003}/Obsidian Tide (2022).mkv': 'movie-1080.mkv',
  'Lantern Bay (2020) {tvdb-80001}/Season 01/Lantern Bay S01E01.mkv': 'episode-1.mkv',
  'Lantern Bay (2020) {tvdb-80001}/Season 01/Lantern Bay S01E02.mkv': 'episode-2.mkv',
}

test('T03 a tree of own files is adopted, a rescan changes no identity, and nothing is downloaded or touched', async ({ page, admin }) => {
  await removeTitle(admin, 'Obsidian Tide', false)
  await removeTitle(admin, 'Lantern Bay', false)
  const folder = await makeTree('t03', { ...TREE, 'Obsidian Tide (2022) {tmdb-90003}/Obsidian Tide-sample.mkv': 'episode-1.mkv' })
  const before = await hashesOf(folder, Object.keys(TREE))
  const downloads = scalar('select count(*) from downloads.download_tasks')

  const root = await addLibraryRoot(admin, 'Own tree', folder)
  await openSignedIn(page, admin.token!, '/console/library')
  await page.getByRole('navigation', { name: 'Library folders' }).getByRole('button', { name: /Own tree/ }).click()
  await page.getByRole('button', { name: 'Scan now' }).click()

  // The scan proposes what it is sure about; nothing is added until somebody says so.
  const files = page.locator('section', { has: page.getByRole('heading', { name: /Files/ }) })
  await expect(files.getByText('Ready to add')).not.toHaveCount(0, { timeout: 60_000 })
  await expect.poll(async () => (await libraryFiles(admin, root.id)).filter((f) => f.state === 'Matched').length, { timeout: 60_000 }).toBe(3)
  expect(((await admin.get<Work[]>('/api/catalog/works')).filter((w) => /Obsidian Tide|Lantern Bay/.test(w.title)))).toHaveLength(0)

  await page.getByRole('button', { name: /Add \d+ ready file/ }).first().click()
  const dialog = page.getByRole('dialog', { name: 'Add to the library?' })
  await expect(dialog).toContainText('not monitored')
  await dialog.getByRole('button', { name: /^Add/ }).click()
  await expect
    .poll(async () => (await libraryFiles(admin, root.id)).filter((f) => f.state === 'Registered').length, { timeout: 90_000 })
    .toBe(3)

  const identities = async () => {
    const works = (await admin.get<Work[]>('/api/catalog/works')).filter((w) => /Obsidian Tide|Lantern Bay/.test(w.title))
    const assets = (await Promise.all(works.map((w) => assetsOf(admin, w.id)))).flat()
    return {
      works: works.map((w) => `${w.title}:${w.id}`).sort(),
      assets: assets.map((a) => `${a.id}:${a.state}`).sort(),
      files: (await libraryFiles(admin, root.id)).map((f) => `${f.path}:${f.state}:${f.match?.workId}`).sort(),
    }
  }
  // A file is "in the library" a moment before its asset is active; the identities are read once all three are.
  await expect.poll(async () => (await identities()).assets.filter((a) => a.endsWith(':Active')).length, { timeout: 60_000 }).toBe(3)
  const first = await identities()
  expect(first.works).toHaveLength(2)
  expect(first.assets).toHaveLength(3)

  // Scanned again, from the screen: the same works, the same files, the same states.
  await page.getByRole('button', { name: 'Scan again' }).click()
  await expect(page.getByRole('button', { name: 'Scan again' })).toBeEnabled({ timeout: 60_000 })
  await scanAndWait(admin, root.id)
  expect(await identities()).toEqual(first)
  // A request made while one is queued joins it, so the count is not exactly the number of clicks.
  expect(Number(scalar(`select count(*) from import.library_scans where root_id = '${root.id}' and state = 'Completed'`))).toBeGreaterThanOrEqual(2)

  // What the scan passed over is named with its reason, relative to the folder, and is still there after a reload.
  await page.reload()
  await page.getByRole('navigation', { name: 'Library folders' }).getByRole('button', { name: /Own tree/ }).click()
  await page.getByText('Skipped', { exact: true }).click()
  const extras = page.getByRole('region', { name: 'Samples, trailers and other extras, by their name' })
  await expect(extras.getByRole('listitem')).toHaveText(['Obsidian Tide (2022) {tmdb-90003}/Obsidian Tide-sample.mkv'])
  await expect(page.getByRole('main')).not.toContainText(`${folder}/Obsidian`)

  // Added without monitoring: no download was started, and the originals are byte for byte what they were.
  expect(scalar('select count(*) from downloads.download_tasks')).toBe(downloads)
  expect(await hashesOf(folder, Object.keys(TREE))).toEqual(before)
  expect((await readdir(join(folder, 'Lantern Bay (2020) {tvdb-80001}', 'Season 01'))).sort()).toEqual([
    'Lantern Bay S01E01.mkv',
    'Lantern Bay S01E02.mkv',
  ])
  await expectNoHorizontalOverflow(page)

  // The film's file goes away, as when a disk is not mounted: every place says the same about it, and nothing looks for another.
  const goals = scalar('select count(*) from acquisition.acquisition_intents')
  const film = (await admin.get<Work[]>('/api/catalog/works')).find((w) => w.title === 'Obsidian Tide')!
  const file = join(folder, 'Obsidian Tide (2022) {tmdb-90003}', 'Obsidian Tide (2022).mkv')
  await rename(file, `${file}.away`)
  await scanAndWait(admin, root.id)
  const missingFiles = async () => (await admin.get<Work & { missingFileCount: number }>(`/api/catalog/works/${film.id}`)).missingFileCount
  await expect.poll(missingFiles, { timeout: 60_000 }).toBe(1)
  for (const path of ['/', '/movies']) {
    await page.goto(path)
    const poster = page.getByRole('main').getByRole('link', { name: /Obsidian Tide/ }).last()
    await expect(poster).toContainText('File missing')
  }
  await page.keyboard.press('Control+k')
  await page.getByRole('combobox', { name: 'Search titles and pages' }).fill('obsidian')
  await expect(page.getByRole('option', { name: /Obsidian Tide/ }).first()).toContainText('File missing')
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(new RegExp(`/works/${film.id}`))
  await expect(page.getByRole('main').getByText('File missing').first()).toBeVisible()
  await expect(page.getByRole('link', { name: 'Play', exact: true })).toHaveCount(0)
  expect(scalar('select count(*) from acquisition.acquisition_intents')).toBe(goals)
  expect(scalar('select count(*) from downloads.download_tasks')).toBe(downloads)

  // It comes back, and so does the film: the same file, ready to play.
  await rename(`${file}.away`, file)
  await scanAndWait(admin, root.id)
  await expect.poll(missingFiles, { timeout: 60_000 }).toBe(0)
  await page.goto(`/works/${film.id}`)
  await expect(page.getByRole('link', { name: 'Play', exact: true }).first()).toBeVisible()
  await expect(page.getByRole('main').getByText('File missing')).toHaveCount(0)
  expect(await identities()).toEqual(first)

  // Leave the titles as they were found, files included, for the journeys that start from them.
  await removeTitle(admin, 'Obsidian Tide', false)
  await removeTitle(admin, 'Lantern Bay', false)
})
