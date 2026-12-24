import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { readdir, readFile } from 'node:fs/promises'
import { join } from 'node:path'
import { e2eDir, keepOutOfTheLog, scalar } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'

// T18: create and verify a backup with the documented tools (the console; the command line is the other documented
// route and needs a second host process, so it is covered by BackupCommandLine's own tests).
// Expected: a valid dump with a matching manifest, a visible status, and no credentials on the screen.

const DATABASE_PASSWORD = process.env.CINOMNI_DB_PASSWORD ?? 'cinomni_dev'

test('T18 a backup is taken and checked from the console, the dump matches its manifest, and no secret is shown @mobile', async ({ page, admin }) => {
  const folder = join(e2eDir, 'backups')
  const before = (await readdir(folder)).filter((f) => f.endsWith('.dump'))
  const began = scalar('select now()')

  await openSignedIn(page, admin.token!, '/console')
  await page.getByRole('button', { name: 'Back up now' }).click()

  // A new set appears in the list, and the card says when the last good one was taken.
  await expect.poll(async () => (await readdir(folder)).filter((f) => f.endsWith('.dump')).length, { timeout: 120_000 }).toBe(before.length + 1)
  const dump = (await readdir(folder)).filter((f) => f.endsWith('.dump') && !before.includes(f))[0]!
  const stamp = dump.replace(/\.dump$/, '')
  const set = page.getByRole('listitem').filter({ hasText: stamp.replace('cinomni-', '') })
  await expect(set).toBeVisible({ timeout: 60_000 })
  await expect(page.getByText('None yet')).toHaveCount(0)

  // Checked from the console: the badge turns to good.
  await set.getByRole('button', { name: 'Check this set' }).click()
  await expect(set.getByText('Checked and good')).toBeVisible({ timeout: 120_000 })

  // The files: the manifest's hash is the dump's hash, and PostgreSQL's own tool can read the dump.
  const manifest = JSON.parse(await readFile(join(folder, `${stamp}.manifest.json`), 'utf8')) as { dumpSha256: string }
  const actual = createHash('sha256').update(await readFile(join(folder, dump))).digest('hex')
  expect(manifest.dumpSha256).toBe(actual)
  const listing = execFileSync('pg_restore', ['--list', join(folder, dump)], { encoding: 'utf8' })
  for (const schema of ['identity', 'catalog', 'library', 'downloads']) expect(listing).toContain(` ${schema}`)

  // What the installation says about it: status through the API, with a verified set, and nothing secret in it or on the page.
  const status = JSON.stringify(await admin.get('/api/operations/backup'))
  expect(status).toContain(stamp.replace('cinomni-', ''))
  const shown = (await page.getByRole('main').innerText()) + status
  // The values, not the names: the page may explain what a master key is, but must never hold one.
  const masterKey = keepOutOfTheLog((await readFile(join(e2eDir, 'master.key'), 'utf8')).trim())
  for (const secret of [DATABASE_PASSWORD, 'Password=', masterKey, e2eDir]) expect(shown).not.toContain(secret)
  // The audit names this very set: it was created and then checked, both under the stamp of the dump, after the test began.
  const subject = stamp.replace('cinomni-', '')
  for (const action of ['backup.created', 'backup.verified']) {
    await expect
      .poll(
        () => scalar(`select count(*) from operations.admin_audit where action = '${action}' and subject_id = '${subject}' and outcome = 'Succeeded' and at >= '${began}'`),
        { message: `the audit entry ${action}`, timeout: 30_000 },
      )
      .toBe('1')
  }
  const audit = JSON.stringify(await admin.get('/api/operations/audit'))
  expect(audit).toContain(subject)
  expect(audit).not.toContain(DATABASE_PASSWORD)
  await expectNoHorizontalOverflow(page)
  // The pages that list the installation's settings and accounts hold no secret either.
  for (const path of ['/console/users', '/console/indexers']) {
    await page.goto(path)
    await expect(page.getByRole('main')).toBeVisible()
    const text = await page.getByRole('main').innerText()
    for (const secret of [DATABASE_PASSWORD, 'Password=', masterKey, e2eDir]) expect(text).not.toContain(secret)
  }
})
