import { createHash } from 'node:crypto'
import { execFileSync } from 'node:child_process'
import { readdir, readFile, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { control } from '../support/api'
import { e2eDir } from '../support/env'
import { expect, expectNoHorizontalOverflow, openSignedIn, test } from '../support/fixtures'
import { attentionOf, expectAttentionClear } from '../support/recovery'
import {
  addTitle,
  assetsOf,
  adoptOwnMovie,
  removeTitle,
  searchTarget,
  setIndexer,
  targetOf,
  waitForAsset,
} from '../support/world'
import type { Api } from '../support/api'

// T24: simulate low space with a test quota, then restore capacity.
// Expected: the guard pauses writes, protected files stay intact, recovery is visible.
//
// The quota is the product's own drill (Storage:AllowSimulation and Storage:SimulationFile, documented in
// docs/administration/storage-and-cleanup.md): the host of the journeys turns it on and the journey writes
// the file. Imports copy in this journey, as they do when the library is on another disk than the downloads;
// on one disk they link and need no room, which is not what a full library disk is about.

const SIMULATION = join(e2eDir, 'storage-simulation.txt')
const GIB = 1024 * 1024 * 1024

/** The SHA-256 of every file the installation holds for the household: what it imported and the viewer's own. */
async function hashLibrary(): Promise<Record<string, string>> {
  const hashes: Record<string, string> = {}
  const walk = async (root: string, directory: string): Promise<void> => {
    for (const entry of await readdir(directory, { withFileTypes: true })) {
      const path = join(directory, entry.name)
      if (entry.isDirectory()) await walk(root, path)
      else hashes[path.slice(e2eDir.length)] = createHash('sha256').update(await readFile(path)).digest('hex')
    }
  }
  for (const folder of ['library', 'media']) await walk(join(e2eDir, folder), join(e2eDir, folder))
  return hashes
}

interface ImportView {
  id: string
  workId: string
  state: string
  reasonCode: string | null
  waitingSince: string | null
  nextAttemptAt: string | null
}

interface TaskView {
  name: string
  state: string
  holdCode: string | null
  storageHeld: boolean
  progress: number
}

const importOf = async (api: Api, workId: string) => (await api.get<ImportView[]>('/api/imports/')).find((i) => i.workId === workId)
const taskNamed = async (api: Api, prefix: string) => (await api.get<TaskView[]>('/api/downloads/')).find((t) => t.name.startsWith(prefix))

async function grab(api: Api, title: string, year: number, externalId: string, guid: string): Promise<string> {
  await setIndexer(api, false)
  await removeTitle(api, title)
  const work = await addTitle(api, 'Movie', title, year, externalId)
  const target = await targetOf(api, work.id)
  await setIndexer(api, true)
  const wanted = (await searchTarget(api, target.id)).find((c) => c.releaseGuid === guid)!
  await api.post(`/api/decision/evaluations/${wanted.evaluationId}/grab`)
  await setIndexer(api, false)
  return work.id
}

test.afterEach(async () => {
  // Space is back and the engine moves again, whatever happened above.
  await writeFile(SIMULATION, `*=${500 * GIB}\n`)
  await control('POST', '/engine/hold', { hold: false })
  await control('POST', '/import/copy-only', { copyOnly: false })
})

test('T24 space runs out: downloads pause, an import that needs a copy waits, a conversion is refused, what is there is untouched, and all of it goes on by itself', async ({ page, admin, allowConsole }) => {
  // Its waits, each with a limit of its own, add up to more than the default for a whole journey.
  test.setTimeout(240_000)
  // Two waits of the product are waited out here: see the last one.
  test.slow()
  allowConsole(/503.*playback\/sessions|409.*playback\/sessions|playback\/sessions/)
  await writeFile(SIMULATION, `*=${500 * GIB}\n`)
  // The viewer's own file is an MP4 with AAC sound, which the browser plays as it is: Direct Play needs no room.
  await removeTitle(admin, 'Cobalt Fields', false)
  const mp4 = join(e2eDir, 'fixtures', 'movie-1080-direct.mp4')
  execFileSync('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-y', '-i', join(e2eDir, 'fixtures', 'movie-1080.mkv'), '-map', '0:v', '-map', '0:a', '-c:v', 'copy', '-c:a', 'aac', '-movflags', '+faststart', mp4])
  const existing = await adoptOwnMovie(admin, 'Cobalt Fields (2018) {tmdb-90004}', 'movie-1080-direct.mp4', 'Cobalt Fields')
  await control('POST', '/import/copy-only', { copyOnly: true })
  await control('POST', '/engine/hold', { hold: true })

  // Two transfers: one will finish while the library has no room, the other is still on its way when the downloads disk fills.
  const finishing = await grab(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const inFlight = await grab(admin, 'Obsidian Tide', 2022, '90003', 'obsidian-2160')
  await expect.poll(async () => (await taskNamed(admin, 'Glass.Meridian'))?.state, { timeout: 30_000 }).toBe('Downloading')
  await expect.poll(async () => (await taskNamed(admin, 'Obsidian.Tide'))?.state, { timeout: 30_000 }).toBe('Downloading')
  await control('POST', '/engine/advance', { fraction: 0.5 })

  const libraryBefore = await hashLibrary()
  expect(Object.keys(libraryBefore).length).toBeGreaterThan(0)
  const assetsBefore = (await assetsOf(admin, existing.workId)).map((a) => a.id)

  // The library fills first. The finished transfer's import needs a copy and says it waits for room.
  await writeFile(SIMULATION, `Library=1000\n`)
  await control('POST', '/engine/advance', { fraction: 1, release: 'glass-1080' })
  await expect.poll(async () => (await importOf(admin, finishing))?.reasonCode, { message: 'the import to wait for room', timeout: 60_000 }).toBe('import.storage_low')
  const waiting = (await importOf(admin, finishing))!
  expect(waiting.waitingSince).not.toBeNull()
  expect(waiting.nextAttemptAt).not.toBeNull()
  expect((await assetsOf(admin, finishing)).length).toBe(0)

  // Then every area: the transfer on its way stops where it is, with its reason.
  await writeFile(SIMULATION, `*=1000\n`)
  await expect.poll(async () => (await taskNamed(admin, 'Obsidian.Tide'))?.holdCode, { message: 'the download to pause for room', timeout: 60_000 }).toBe('downloads.storage_low')
  const paused = (await taskNamed(admin, 'Obsidian.Tide'))!
  expect(paused.progress).toBeGreaterThanOrEqual(0.5)

  await openSignedIn(page, admin.token!, '/activity')
  await expect(page.getByText('Waiting for disk space')).toBeVisible()
  await expect(page.getByText(/paused because the download disk is below its free-space floor/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Resume' })).toHaveCount(0)
  await expectNoHorizontalOverflow(page)

  // The console shows it: the storage areas say so, and so does the list of what needs a person.
  await page.goto('/console')
  await expect(page.getByText(/Free space is being simulated for a drill/)).toBeVisible()
  await expect(page.getByText('Low on space').first()).toBeVisible()
  const panel = page.getByRole('region', { name: 'Needs attention' })
  await expect(panel.getByRole('listitem').filter({ hasText: /is not taking writes/ }).first()).toContainText('It is below its free-space floor.')
  await expectNoHorizontalOverflow(page)

  // A file that is there plays as it is; a new conversion is refused, and the message says why.
  const opening = page.waitForResponse((r) => r.url().endsWith('/api/playback/sessions') && r.request().method() === 'POST')
  await openSignedIn(page, admin.token!, `/watch/${existing.id}`)
  const ticket = (await (await opening).json()) as { method: string; media: { qualities: { id: string; label?: string }[] } }
  expect(ticket.method).toBe('DirectPlay')
  const video = page.locator('video')
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 0), { timeout: 45_000 }).toBe(true)
  const rung = (q: { id: string }) => Number(q.id.match(/\d+/)?.[0] ?? Infinity)
  const lower = [...ticket.media.qualities].filter((q) => Number.isFinite(rung(q))).sort((a, b) => rung(a) - rung(b))[0]!
  await page.mouse.move(400, 400)
  await page.mouse.move(420, 420)
  const settings = page.getByRole('dialog', { name: 'Playback settings' })
  if (!(await settings.isVisible())) await page.getByRole('button', { name: 'Settings' }).click()
  await settings.getByRole('button', { name: /^Quality/ }).click()
  await settings.getByRole('radio', { name: new RegExp(lower.label ?? lower.id, 'i') }).click()
  await expect(page.getByText(/The server is low on disk space, so this video cannot be converted right now/)).toBeVisible()
  await expect(page.getByText(/Videos that play without conversion still work/)).toBeVisible()
  await expectNoHorizontalOverflow(page)

  // Nothing on the disk was touched, and nothing half-written was left in the library.
  expect(await hashLibrary()).toEqual(libraryBefore)
  expect((await assetsOf(admin, existing.workId)).map((a) => a.id)).toEqual(assetsBefore)
  expect((await importOf(admin, finishing))?.reasonCode).toBe('import.storage_low')

  // Room comes back. Nobody presses anything.
  await writeFile(SIMULATION, `*=${500 * GIB}\n`)
  await expect.poll(async () => (await taskNamed(admin, 'Obsidian.Tide'))?.holdCode, { message: 'the download to go on', timeout: 90_000 }).toBeNull()
  // Said more than once: the task goes on a moment before the engine hears of it, and a paused transfer does not advance.
  await expect
    .poll(
      async () => {
        await control('POST', '/engine/advance', { fraction: 1 })
        return (await taskNamed(admin, 'Obsidian.Tide'))?.state
      },
      { message: 'the transfer to finish', timeout: 30_000 },
    )
    .toBe('Seeding')
  await waitForAsset(admin, inFlight)
  // An import that found no room waits a minute, and whatever is due is looked at once a minute.
  const landed = await waitForAsset(admin, finishing, undefined, 150_000)
  expect(landed.state).toBe('Active')
  await expectAttentionClear(admin)
  expect((await attentionOf(admin)).count).toBe(0)
  // The viewer's own file is not left behind for the journeys that follow.
  await removeTitle(admin, 'Cobalt Fields', false)
  for (const [path, hash] of Object.entries(libraryBefore)) {
    expect(createHash('sha256').update(await readFile(e2eDir + path)).digest('hex')).toBe(hash)
  }
})

