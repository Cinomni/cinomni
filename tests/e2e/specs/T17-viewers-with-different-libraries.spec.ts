import { Api } from '../support/api'
import { newSecret, scalar } from '../support/env'
import { expect, openSignedIn, test } from '../support/fixtures'
import { addTitle, createMember, ensureMovie, setSetting } from '../support/world'

// T17: switch between viewers with different libraries and content ceilings.
// Expected: hidden items behave as missing, and private progress never crosses accounts.

const TICKS_PER_SECOND = 10_000_000
const ABSENT = '01a2a6c2-0000-7000-8000-000000000000'

test('T17 each viewer sees their own library, what is hidden answers like what is missing, and progress stays private', async ({ page, admin, allowConsole }) => {
  allowConsole(/status of 404/)
  await setSetting(admin, 'metadata.contentRatingRegion', 'US')
  // The classification is read when a title's details are fetched, so it is fetched again now that a region is set.
  const glass = await ensureMovie(admin, 'Glass Meridian', 2021, '90002', 'glass-1080')
  const cobalt = await ensureMovie(admin, 'Cobalt Fields', 2018, '90004', 'cobalt-1080')
  await addTitle(admin, 'Movie', 'Glass Meridian', 2021, '90002')
  await addTitle(admin, 'Movie', 'Cobalt Fields', 2018, '90004')
  expect(scalar(`select content_rating from catalog.works where id = '${glass.work.id}'`)).toBe('R')

  // A shelf only its guests may open, holding the film rated for everybody; the other film stays on the open shelf.
  const shelf = await admin.post<{ collectionId: string }>('/api/catalog/collections', {
    name: `Guest shelf ${newSecret().slice(0, 5)}`,
    kind: 'Movies',
    accessMode: 'Restricted',
  })
  await admin.put(`/api/catalog/works/${cobalt.work.id}/collection`, { collectionId: shelf.collectionId })

  // Viewer A: a guest of the shelf, with a ceiling of PG. Viewer B: no guest, no ceiling.
  const a = await createMember(admin, 'viewer-a')
  const b = await createMember(admin, 'viewer-b')
  await admin.put(`/api/catalog/collections/${shelf.collectionId}/grants/${a.id}`)
  await admin.put(`/api/identity/users/${a.id}/permissions`, { canRequest: true, requestsAutoApproved: false, openRequestLimit: null, contentCeiling: 'PG' })
  const apiA = await Api.login(a.username, a.password)
  const apiB = await Api.login(b.username, b.password)

  const titles = async (api: Api) => (await api.get<{ title: string }[]>('/api/catalog/works')).map((w) => w.title)
  const seenByA = await titles(apiA)
  const seenByB = await titles(apiB)
  expect(seenByA).toContain('Cobalt Fields')
  expect(seenByA).not.toContain('Glass Meridian')
  expect(seenByB).toContain('Glass Meridian')
  expect(seenByB).not.toContain('Cobalt Fields')

  // Hidden is missing: the same status as a title that never existed, for the work and for its file, on every route.
  for (const [api, hidden] of [[apiA, glass], [apiB, cobalt]] as const) {
    const absentStatus = (await api.request('GET', `/api/catalog/works/${ABSENT}`)).status
    expect(absentStatus).toBe(404)
    expect((await api.request('GET', `/api/catalog/works/${hidden.work.id}`)).status).toBe(absentStatus)
    expect((await api.request('GET', `/api/library/assets/${hidden.asset.id}`)).status).toBe(
      (await api.request('GET', `/api/library/assets/${ABSENT}`)).status,
    )
    const start = (assetId: string) =>
      api.request('POST', '/api/playback/sessions', { assetId, capability: { videoCodecs: ['h264'], audioCodecs: ['aac'], containers: ['mp4'] } })
    expect((await start(hidden.asset.id)).status).toBe((await start(ABSENT)).status)
    // Asked for by id, among the newest, or by its name: left out, like the one that never existed.
    expect(await api.get<unknown[]>(`/api/catalog/works/by-ids?ids=${hidden.work.id}&ids=${ABSENT}`)).toEqual([])
    const recent = await api.get<{ featured: { id: string } | null; items: { id: string }[] }>('/api/catalog/works/recent?limit=50')
    expect([recent.featured?.id, ...recent.items.map((w) => w.id)]).not.toContain(hidden.work.id)
    const found = await api.get<{ total: number }>(`/api/catalog/works/page?sort=Relevance&q=${encodeURIComponent(hidden.work.title)}`)
    expect(found.total).toBe(0)
  }

  // A plays what they may see, pauses, and leaves a position behind.
  await openSignedIn(page, apiA.token!, '/movies')
  await expect(page.getByRole('link', { name: /Cobalt Fields/ }).first()).toBeVisible()
  await expect(page.getByRole('link', { name: /Glass Meridian/ })).toHaveCount(0)
  await page.getByRole('link', { name: /Cobalt Fields/ }).first().click()
  await page.getByRole('link', { name: 'Play' }).first().click()
  const video = page.locator('video')
  // Well past the first twentieth of the film (two seconds of this one), under which leaving it means starting over.
  await expect.poll(() => video.evaluate((v: HTMLVideoElement) => v.readyState >= 2 && v.currentTime > 4), { timeout: 60_000 }).toBe(true)
  await page.mouse.move(300, 300)
  await page.mouse.move(320, 320)
  await page.getByRole('button', { name: 'Pause' }).click()
  await expect.poll(async () => ((await apiA.get<{ positionTicks: number } | null>(`/api/playback/progress/${cobalt.asset.id}`))?.positionTicks ?? 0) / TICKS_PER_SECOND).toBeGreaterThan(1)

  // The same browser then becomes B: nothing of A's library or progress is left on the screen.
  await page.goto('/')
  await expect(page.getByRole('heading', { name: 'Continue watching' })).toBeVisible()
  await page.getByTitle('Sign out').click()
  await page.getByLabel('Username').fill(b.username)
  await page.getByLabel('Password').fill(b.password)
  await page.getByRole('button', { name: 'Sign in' }).click()
  await expect(page.getByLabel('Password')).toBeHidden()
  // Home and the search field, before anything is loaded again.
  await expect(page.getByRole('heading', { name: 'Recently added' })).toBeVisible()
  await expect(page.getByRole('main')).toContainText('Glass Meridian')
  await expect(page.getByRole('main')).not.toContainText('Cobalt Fields')
  await expect(page.getByRole('heading', { name: 'Continue watching' })).toHaveCount(0)
  await page.keyboard.press('Control+k')
  await page.getByRole('combobox', { name: 'Search titles and pages' }).fill('cobalt')
  await expect(page.getByRole('option', { name: /movie called/ })).toBeVisible()
  await expect(page.getByText('Searching your library')).toHaveCount(0)
  await expect(page.getByRole('option', { name: /^Cobalt Fields/ })).toHaveCount(0)
  await page.keyboard.press('Escape')
  await page.goto('/movies')
  await expect(page.getByRole('link', { name: /Glass Meridian/ }).first()).toBeVisible()
  await expect(page.getByRole('link', { name: /Cobalt Fields/ })).toHaveCount(0)
  await expect(page.getByText('Continue watching')).toHaveCount(0)

  // The hidden title's page looks like a page that does not exist.
  await page.goto(`/works/${cobalt.work.id}`)
  await expect(page.getByRole('main')).toContainText('This title could not be found.')
  const hiddenPage = await page.getByRole('main').innerText()
  await page.goto(`/works/${ABSENT}`)
  await expect.poll(() => page.getByRole('main').innerText()).toBe(hiddenPage)
  await page.goto(`/watch/${cobalt.asset.id}`)
  await expect(page.locator('video')).toHaveCount(0)

  // Progress is private, in the API as well. (A's browser session ended with the sign-out; A signs in again for the API.)
  const apiA2 = await Api.login(a.username, a.password)
  // "Nothing to resume" is what it says for B, exactly as for a file that does not exist.
  const none = await apiB.request('GET', `/api/playback/progress/${cobalt.asset.id}`)
  expect(none.status).toBe((await apiB.request('GET', `/api/playback/progress/${ABSENT}`)).status)
  expect(none.text).toBe('')
  expect(await apiB.get<unknown[]>('/api/playback/in-progress?limit=20')).toEqual([])
  expect((await apiA2.get<{ workId: string | null }[]>('/api/playback/in-progress?limit=20')).map((p) => p.workId)).toContain(cobalt.work.id)
  expect((await apiA2.request('GET', `/api/playback/progress/${glass.asset.id}`)).text).toBe('')

  // Lifting A's ceiling shows the film rated above it, and putting it back hides it again: the rule is the stored one.
  await admin.put(`/api/identity/users/${a.id}/permissions`, { canRequest: true, requestsAutoApproved: false, openRequestLimit: null, contentCeiling: null })
  expect(await titles(apiA2)).toContain('Glass Meridian')
  await admin.put(`/api/identity/users/${a.id}/permissions`, { canRequest: true, requestsAutoApproved: false, openRequestLimit: null, contentCeiling: 'PG' })
  expect(await titles(apiA2)).not.toContain('Glass Meridian')
  await setSetting(admin, 'metadata.contentRatingRegion', null)
})
