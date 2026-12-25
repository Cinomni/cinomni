import { scalar } from '../support/env'
import { expect, openSignedIn, test } from '../support/fixtures'
import { addLibraryRoot, libraryFiles, makeTree, removeTitle, scanAndWait } from '../support/world'

// T22: correct an ambiguous file and run the scanner again.
// Expected: the choice persists, unmatched items remain reviewable.

const TREE = {
  'Mystery Reel.mkv': 'movie-1080.mkv',
  'Unlabelled Clip.mkv': 'episode-1.mkv',
}

test('T22 an ambiguous file is given its title, the choice survives a rescan, and the other stays up for review', async ({ page, admin }) => {
  await removeTitle(admin, 'Glass Meridian', false)
  const folder = await makeTree('t22', TREE)
  const root = await addLibraryRoot(admin, 'Ambiguous files', folder)
  await scanAndWait(admin, root.id)

  const stateOf = async (name: string) => (await libraryFiles(admin, root.id)).find((f) => f.path === name)
  expect((await stateOf('Mystery Reel.mkv'))?.state).toBe('NeedsReview')
  expect((await stateOf('Unlabelled Clip.mkv'))?.state).toBe('NeedsReview')

  await openSignedIn(page, admin.token!, '/console/library')
  await page.getByRole('navigation', { name: 'Library folders' }).getByRole('button', { name: /Ambiguous files/ }).click()
  await page.getByRole('checkbox', { name: 'Select Mystery Reel.mkv' }).check()
  await page.getByRole('region', { name: 'Selected files' }).getByRole('button', { name: 'Set title' }).click()
  const dialog = page.getByRole('dialog', { name: 'What is this file?' })
  await dialog.getByLabel('Search by title').fill('Glass Meridian')
  await dialog.getByRole('button', { name: 'Search', exact: true }).click()
  await dialog.getByRole('button', { name: 'Use Glass Meridian' }).click()
  await dialog.getByRole('button', { name: 'Close' }).click()
  await expect(dialog).toBeHidden()

  // The correction is stored on the file and locked against the scanner's own opinion.
  await expect
    .poll(async () => (await stateOf('Mystery Reel.mkv'))?.match?.title, { message: 'the file to carry the chosen title' })
    .toBe('Glass Meridian')
  const chosen = await stateOf('Mystery Reel.mkv')
  expect(chosen?.match?.locked).toBe(true)
  expect(chosen?.state).not.toBe('NeedsReview')

  // Scanned again, twice for good measure: the choice stays, the other file is still waiting for a person.
  await scanAndWait(admin, root.id)
  await scanAndWait(admin, root.id)
  const after = await stateOf('Mystery Reel.mkv')
  expect(after?.match?.title).toBe('Glass Meridian')
  expect(after?.match?.locked).toBe(true)
  expect(after?.state).toBe(chosen?.state)
  const other = await stateOf('Unlabelled Clip.mkv')
  expect(other?.state).toBe('NeedsReview')
  expect(other?.match?.locked ?? false).toBe(false)

  // Still reviewable on the screen, with the reason it is doubtful.
  await page.reload()
  await page.getByRole('navigation', { name: 'Library folders' }).getByRole('button', { name: /Ambiguous files/ }).click()
  await page.getByRole('group', { name: 'Filter by state' }).getByRole('button', { name: /Needs review/ }).click()
  await expect(page.getByRole('checkbox', { name: 'Select Unlabelled Clip.mkv' })).toBeVisible()
  await expect(page.getByRole('checkbox', { name: 'Select Mystery Reel.mkv' })).toHaveCount(0)

  // The persisted lock is what the scanner honours.
  expect(scalar(`select count(*) from import.library_files where root_id = '${root.id}' and match_locked`)).toBe('1')
  await removeTitle(admin, 'Glass Meridian', false)
})
