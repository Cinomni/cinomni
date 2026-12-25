import { expect } from '@playwright/test'
import { copyFile, mkdir, readFile } from 'node:fs/promises'
import { createHash } from 'node:crypto'
import { extname, join } from 'node:path'
import { Api } from './api'
import { e2eDir, newSecret, scalar, sql } from './env'

/** The name the indexer fake of the test host answers to (see World.cs). */
const INDEXER_NAME = 'E2E Indexer'

export interface Work {
  id: string
  kind: 'Movie' | 'Series'
  title: string
}

export interface Asset {
  id: string
  workId: string
  state: string
  unitIds: string[]
}

export interface Target {
  id: string
  workId: string
  monitored: boolean
  mode: string
  seasonNumber: number | null
  episodeNumber: number | null
  isMissing: boolean
  airDate: string | null
}

export interface Candidate {
  evaluationId: string
  releaseGuid: string
  releaseTitle: string
  verdict: string
  isRecommended: boolean
  reasons: { rule: string; outcome: string; rejection: string | null }[]
}

/**
 * The indexer exists and is enabled or not, as the journey needs. Disabled means nothing searches on
 * its own, which is what lets a journey look at a title before anything is downloaded for it.
 */
export async function setIndexer(api: Api, enabled: boolean): Promise<void> {
  const indexers = await api.get<{ id: string; name: string }[]>('/api/discovery/indexers')
  let id = indexers.find((i) => i.name === INDEXER_NAME)?.id
  if (!id) {
    // The address is never contacted: the test host answers searches itself. It only has to pass the
    // product's own rule that an indexer address is a public one.
    const created = await api.post<{ indexerId: string }>('/api/discovery/indexers', {
      name: INDEXER_NAME,
      protocol: 'Torznab',
      baseUrl: 'https://indexer.e2e.example/',
      priority: 25,
    })
    id = created.indexerId
  }
  await api.put(`/api/discovery/indexers/${id}/enabled`, { enabled })
}

/** Adds a title the way the Add page does and returns it; adding one that exists returns the existing work. */
export async function addTitle(api: Api, kind: 'Movie' | 'Series', title: string, year: number, externalId: string): Promise<Work> {
  const body = {
    title,
    year,
    externalIds: [{ provider: kind === 'Movie' ? 'Tmdb' : 'Tvdb', value: externalId }],
  }
  const created = await api.post<{ workId: string }>(kind === 'Movie' ? '/api/catalog/works' : '/api/catalog/series', body)
  // The Add page also asks for the provider's description right after adding; the units of a series come from it.
  await api.post('/api/metadata/refresh', {
    workId: created.workId,
    provider: kind === 'Movie' ? 'tmdb' : 'tvdb',
    externalId,
    kind,
  })
  return { id: created.workId, kind, title }
}

/** The target Monitoring opened for a work. It is made by an event after the work is added, so this waits for it. */
export async function targetOf(api: Api, workId: string): Promise<Target> {
  let target: Target | undefined
  await expect
    .poll(
      async () => {
        const answer = await api.request('GET', `/api/monitoring/works/${workId}/target`)
        if (answer.status === 200) target = answer.json as Target
        return answer.status
      },
      { message: `a monitoring target for ${workId}`, timeout: 30_000 },
    )
    .toBe(200)
  return target!
}

export async function assetsOf(api: Api, workId: string): Promise<Asset[]> {
  return api.get<Asset[]>(`/api/library/assets/?workId=${workId}`)
}

/** Asks every enabled indexer about a target, as the interactive search dialog does. */
export async function searchTarget(api: Api, targetId: string): Promise<Candidate[]> {
  const result = await api.post<{ candidates: Candidate[] }>(`/api/decision/targets/${targetId}/search`)
  return result.candidates
}

/** Takes the named release for a target and waits for the real pipeline (grab, transfer, import, probe) to give the unit a file. */
async function acquire(api: Api, work: Work, targetId: string, releaseGuid: string, unitId?: string): Promise<Asset> {
  await setIndexer(api, true)
  const candidates = await searchTarget(api, targetId)
  const wanted = candidates.find((c) => c.releaseGuid === releaseGuid)
  if (!wanted) throw new Error(`The indexer fake did not offer '${releaseGuid}' for ${work.title}.`)
  await api.post(`/api/decision/evaluations/${wanted.evaluationId}/grab`)
  return waitForAsset(api, work.id, unitId)
}

/**
 * Makes sure a movie is in the library with a file, by adding it and taking the named release. A movie
 * that already has a file is left alone, so every journey that needs one can ask without caring who got
 * there first. The indexer stays off while the title is added: nothing may search on its own.
 */
export async function ensureMovie(api: Api, title: string, year: number, externalId: string, releaseGuid: string): Promise<{ work: Work; asset: Asset }> {
  await setIndexer(api, false)
  const work = await addTitle(api, 'Movie', title, year, externalId)
  const existing = (await assetsOf(api, work.id)).find((a) => a.state === 'Active')
  if (existing) return { work, asset: existing }
  const target = await targetOf(api, work.id)
  return { work, asset: await acquire(api, work, target.id, releaseGuid) }
}

/** The same for one episode: the series is added with the Pilot policy so only S01E01 is wanted, then its release is taken. */
export async function ensurePilotEpisode(api: Api, title: string, year: number, externalId: string, releaseGuid: string): Promise<{ work: Work; asset: Asset }> {
  await setIndexer(api, false)
  const work = await addTitle(api, 'Series', title, year, externalId)
  // The pilot's own file: once another journey has taken the whole season, any file of the series is not it.
  const pilot = sql(
    `select target_ref from monitoring.monitored_targets where work_id = '${work.id}' and season_number = 1 and episode_number = 1`,
  )[0]?.[0]
  const existing = (await assetsOf(api, work.id)).find((a) => a.state === 'Active' && pilot !== undefined && a.unitIds.includes(pilot))
  if (existing) return { work, asset: existing }
  await targetOf(api, work.id)
  await api.put(`/api/monitoring/works/${work.id}/policy`, { mode: 'Pilot' })
  let episode: string[] | undefined
  await expect
    .poll(
      () => {
        episode = sql(
          `select id, target_ref from monitoring.monitored_targets where work_id = '${work.id}' and season_number = 1 and episode_number = 1`,
        )[0]
        return episode !== undefined
      },
      { message: 'the target of S01E01', timeout: 30_000 },
    )
    .toBe(true)
  return { work, asset: await acquire(api, work, episode![0]!, releaseGuid, episode![1]!) }
}

/** Waits until the work (or, for an episode, its unit) has an active file. */
export async function waitForAsset(api: Api, workId: string, unitId?: string, timeout = 90_000): Promise<Asset> {
  let found: Asset | undefined
  await expect
    .poll(
      async () => {
        found = (await assetsOf(api, workId)).find(
          (a) => a.state === 'Active' && (unitId === undefined || a.unitIds.includes(unitId)),
        )
        return found !== undefined
      },
      { message: `an active file for ${workId}`, timeout, intervals: [500, 1000, 1000, 2000] },
    )
    .toBe(true)
  return found!
}

interface LibraryRootView {
  id: string
  path: string
}

interface LibraryFileView {
  id: string
  state: string
  path: string
}

/**
 * Puts one of the generated media files where somebody keeps their own films (outside every folder
 * Cinomni manages), adds that folder, scans it and adds what the scan was sure about: the path the
 * "I only want to play my own media" installation takes. The folder name carries a provider id, which
 * is one of the ways a file is "sure".
 */
export async function adoptOwnMovie(api: Api, folder: string, fixture: string, title: string): Promise<Asset> {
  const directory = join(e2eDir, 'media', folder)
  await mkdir(directory, { recursive: true })
  const name = `${title}${extname(fixture)}`
  await copyFile(join(e2eDir, 'fixtures', fixture), join(directory, name))

  // One folder of own media per installation: a journey that comes after another that added it uses it.
  const mediaPath = join(e2eDir, 'media')
  const known = (await api.get<LibraryRootView[]>('/api/imports/library/roots')).find((r) => r.path === mediaPath)
  const root =
    known ??
    (await api.post<LibraryRootView>('/api/imports/library/roots', { name: 'Own media', path: mediaPath, autoAdopt: false }))
  await api.post(`/api/imports/library/roots/${root.id}/scans`)

  let file: LibraryFileView | undefined
  await expect
    .poll(
      async () => {
        const page = await api.get<{ items: LibraryFileView[] }>(
          `/api/imports/library/files?rootId=${root.id}&limit=50`,
        )
        // By its own name: another journey may have left a file of this title there, which nothing deletes.
        file = page.items.find((f) => f.path.includes(folder) && f.path.endsWith(name))
        return file?.state
      },
      { message: 'the scan to propose the file', timeout: 60_000 },
    )
    .toBe('Matched')

  await api.post('/api/imports/library/files/adopt', { fileIds: [file!.id] })

  let work: Work | undefined
  await expect
    .poll(
      async () => {
        work = (await api.get<Work[]>('/api/catalog/works')).find((w) => w.title === title)
        return work !== undefined
      },
      { message: 'the adopted title to exist', timeout: 60_000 },
    )
    .toBe(true)
  return waitForAsset(api, work!.id)
}

/**
 * Removes every work of this name, files included, so a journey starts from a title nobody has touched. The
 * answer comes before its transfers and its files are let go, which happens in the background: a journey that left
 * in the meantime changed what the next one was looking at, and a scan in the meantime took a new file for a copy of
 * the one on its way out.
 */
export async function removeTitle(api: Api, title: string, deleteFiles = true): Promise<void> {
  const works = (await api.get<Work[]>('/api/catalog/works')).filter((w) => w.title === title)
  for (const work of works) {
    await api.request('DELETE', `/api/catalog/works/${work.id}?deleteFiles=${deleteFiles}`)
    await expect
      .poll(() => scalar(`select count(*) from downloads.download_tasks where work_id = '${work.id}' and state <> 'Removed'`), {
        message: `the transfers of ${title} to be let go`,
        timeout: 30_000,
      })
      .toBe('0')
    await expect
      .poll(() => scalar(`select count(*) from import.library_files where work_id = '${work.id}'`), {
        message: `the files of ${title} to be let go`,
        timeout: 30_000,
      })
      .toBe('0')
  }
}

/** An account of the household, made through the administrator's own API, with a name no other run or journey shares. */
export async function createMember(api: Api, prefix: string): Promise<{ id: string; username: string; password: string }> {
  const username = `${prefix}-${newSecret().slice(0, 8)}`.toLowerCase()
  const password = newSecret()
  const created = await api.post<{ userId: string }>('/api/identity/users', { username, password, role: 'Member' })
  return { id: created.userId, username, password }
}

export interface LibraryRoot {
  id: string
  name: string
  path: string
}

export interface LibraryFile {
  id: string
  state: string
  path: string
  reason: string | null
  match: { title: string; year: number | null; workId: string | null; locked: boolean } | null
}

/**
 * Lays out a small tree of the household's own files under a folder of this run, copying generated
 * fixtures to the names given (relative paths). The folder lives beside the managed ones and never inside them.
 */
export async function makeTree(name: string, files: Record<string, string>): Promise<string> {
  const root = join(e2eDir, 'trees', name)
  for (const [relative, fixture] of Object.entries(files)) {
    const target = join(root, relative)
    await mkdir(join(target, '..'), { recursive: true })
    await copyFile(join(e2eDir, 'fixtures', fixture), target)
  }
  return root
}

/** The SHA-256 of every file under the given relative paths, so a journey can show the originals were not touched. */
export async function hashesOf(root: string, relatives: string[]): Promise<Record<string, string>> {
  const result: Record<string, string> = {}
  for (const relative of relatives) {
    result[relative] = createHash('sha256').update(await readFile(join(root, relative))).digest('hex')
  }
  return result
}

export async function addLibraryRoot(api: Api, name: string, path: string): Promise<LibraryRoot> {
  return api.post<LibraryRoot>('/api/imports/library/roots', { name, path, autoAdopt: false })
}

export async function libraryFiles(api: Api, rootId: string): Promise<LibraryFile[]> {
  return (await api.get<{ items: LibraryFile[] }>(`/api/imports/library/files?rootId=${rootId}&limit=200`)).items
}

/** Starts a scan of a folder and waits for it to finish. */
export async function scanAndWait(api: Api, rootId: string): Promise<void> {
  const scan = await api.post<{ id: string }>(`/api/imports/library/roots/${rootId}/scans`)
  await expect
    .poll(async () => (await api.get<{ state: string }>(`/api/imports/library/scans/${scan.id}`)).state, {
      message: 'the scan to finish',
      timeout: 60_000,
    })
    .toMatch(/Completed|Failed|Cancelled/)
}

/**
 * Makes sure the first season of a series is in the library with a file per episode, by taking the
 * season pack the indexer fake offers. A season that is already complete is left alone.
 */
export async function ensureSeasonOne(api: Api, title: string, year: number, externalId: string, packGuid: string): Promise<{ work: Work; assets: Asset[]; episodes: string[] }> {
  await setIndexer(api, false)
  const work = await addTitle(api, 'Series', title, year, externalId)
  // The provider's description arrives after the title is added; the episodes are known once it has.
  let episodes: string[] = []
  await expect
    .poll(() => (episodes = sql(`select id from catalog.episodes where work_id = '${work.id}' and season_number = 1 order by number`).map((r) => r[0]!)).length, {
      message: 'the episodes of season 1',
      timeout: 30_000,
    })
    .toBeGreaterThan(0)
  const active = async () => (await assetsOf(api, work.id)).filter((a) => a.state === 'Active')
  if ((await active()).length >= episodes.length && episodes.length > 0) return { work, assets: await active(), episodes }
  await targetOf(api, work.id)
  await api.put(`/api/monitoring/works/${work.id}/policy`, { mode: 'FirstSeason' })
  let season: string | undefined
  await expect
    .poll(() => (season = sql(`select id from monitoring.monitored_targets where work_id = '${work.id}' and kind = 'Season' and season_number = 1`)[0]?.[0]), {
      message: 'the target of season 1',
      timeout: 30_000,
    })
    .toBeDefined()
  await setIndexer(api, true)
  const pack = (await searchTarget(api, season!)).find((c) => c.releaseGuid === packGuid)
  if (!pack) throw new Error(`The indexer fake did not offer '${packGuid}'.`)
  await api.post(`/api/decision/evaluations/${pack.evaluationId}/grab`)
  await setIndexer(api, false)
  await expect.poll(async () => (await active()).length, { message: 'a file for every episode of season 1', timeout: 120_000, intervals: [1000, 2000] }).toBe(episodes.length)
  return { work, assets: await active(), episodes }
}

interface SettingView {
  key: string
  version: number
}

/** Sets an administrator setting the way the Settings page does, with the version it read. */
export async function setSetting(api: Api, key: string, value: string | null): Promise<void> {
  const all = await api.get<SettingView[]>('/api/operations/settings')
  const current = all.find((s) => s.key === key)
  if (!current) throw new Error(`There is no setting '${key}'.`)
  await api.put(`/api/operations/settings/${encodeURIComponent(key)}`, { value, expectedVersion: current.version })
}
