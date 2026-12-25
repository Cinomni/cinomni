import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { administrationApi, catalogApi, libraryApi, monitoringApi, playbackApi } from '@/api/endpoints'
import type { Work } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { ApiError } from '@/lib/api'
import { secondsToTicks } from '@/lib/format'
import { aCurrentUser, aWork, anAuthContext } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { HomePage } from './HomePage'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { setup: vi.fn() },
  catalogApi: { list: vi.fn(), recent: vi.fn(), byIds: vi.fn(), get: vi.fn(), importList: vi.fn() },
  libraryApi: { assets: vi.fn() },
  monitoringApi: { calendar: vi.fn() },
  playbackApi: { continueWatching: vi.fn(), nextUp: vi.fn(), setWatched: vi.fn() },
}))
vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))

/** What the server answers for the newest titles; it opens on the first unless a test says otherwise. */
function recently(items: Work[], featured: Work | null = items[0] ?? null) {
  vi.mocked(catalogApi.recent).mockResolvedValue({ featured, items })
}

function signedInAsMember(canRequest = true) {
  vi.mocked(useAuth).mockReturnValue(
    anAuthContext(
      aCurrentUser({
        isAdministrator: false,
        role: 'Member',
        permissions: { canRequest, requestsAutoApproved: false, openRequestLimit: null },
      }),
    ),
  )
}

beforeEach(() => {
  signedInAsMember()
  vi.mocked(administrationApi.setup).mockResolvedValue({
    playbackOnly: false,
    playbackOnlyByConfiguration: false,
    complete: false,
    steps: [],
  })
  vi.mocked(libraryApi.assets).mockResolvedValue([])
  vi.mocked(monitoringApi.calendar).mockResolvedValue([])
  vi.mocked(playbackApi.continueWatching).mockResolvedValue([])
  vi.mocked(catalogApi.get).mockImplementation((id) => Promise.resolve(aWork({ id })))
})

describe('HomePage', () => {
  it('HomePage_leads_with_resume_when_the_viewer_stopped_part_way_through_the_featured_movie', async () => {
    // Arrange
    recently([
      aWork({ id: 'w1', title: 'Arrival', hasAsset: true, backdropUrl: '/backdrop.jpg' }),
    ])
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'a1', workId: 'w1', state: 'Active', primaryVersionId: null, createdAt: '2026-09-01T00:00:00Z', unitIds: ['w1'] },
    ])
    vi.mocked(playbackApi.continueWatching).mockResolvedValue([
      {
        assetId: 'a1',
        positionTicks: secondsToTicks(42 * 60 + 10),
        unitId: 'w1',
        seasonNumber: null,
        episodeNumber: null,
        episodeTitle: null,
        isNextUp: false,
        durationTicks: secondsToTicks(84 * 60 + 20),
        workId: 'w1',
        updatedAt: '2026-09-20T21:00:00Z',
        work: { kind: 'Movie', title: 'Arrival', posterSmallUrl: null, backdropSmallUrl: null },
      },
    ])

    // Act
    renderWithProviders(<HomePage />)

    // Assert — the hero resumes, and the same title opens the continue-watching row.
    expect(await screen.findByRole('link', { name: 'Resume · 42:10' })).toHaveAttribute('href', '/watch/a1')
    expect(screen.getByRole('link', { name: 'Resume Arrival from 42:10' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Arrival', level: 2 })).toBeInTheDocument()
    // With the runtime known, the tile says how far through the viewer is.
    expect(screen.getByRole('progressbar', { name: 'Arrival progress' })).toHaveAttribute('aria-valuenow', '50')
  })

  it('HomePage_names_the_episode_on_a_series_tile_and_offers_the_next_one_of_a_series_just_finished', async () => {
    // Arrange — one show part way through an episode, another whose last episode was finished.
    recently([
      aWork({ id: 's1', kind: 'Series', title: 'Dark', hasAsset: true }),
      aWork({ id: 's2', kind: 'Series', title: 'Severance', hasAsset: true }),
    ])
    vi.mocked(playbackApi.continueWatching).mockResolvedValue([
      {
        workId: 's1',
        assetId: 'a1',
        unitId: 'u1',
        seasonNumber: 2,
        episodeNumber: 3,
        episodeTitle: 'Lies',
        positionTicks: secondsToTicks(12 * 60 + 10),
        durationTicks: secondsToTicks(50 * 60),
        isNextUp: false,
        updatedAt: '2026-09-20T21:00:00Z',
        work: { kind: 'Series', title: 'Dark', posterSmallUrl: null, backdropSmallUrl: null },
      },
      {
        workId: 's2',
        assetId: 'a2',
        unitId: 'u2',
        seasonNumber: 1,
        episodeNumber: 4,
        episodeTitle: 'The You You Are',
        positionTicks: 0,
        durationTicks: 0,
        isNextUp: true,
        updatedAt: '2026-09-19T21:00:00Z',
        work: { kind: 'Series', title: 'Severance', posterSmallUrl: null, backdropSmallUrl: null },
      },
    ])

    // Act
    renderWithProviders(<HomePage />)

    // Assert
    expect(await screen.findByRole('link', { name: 'Resume Dark S02E03 from 12:10' })).toHaveAttribute('href', '/watch/a1')
    expect(screen.getByText('S02E03 · Resume at 12:10')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Play Severance S01E04' })).toHaveAttribute('href', '/watch/a2')
    expect(screen.getByText('Next: S01E04')).toBeInTheDocument()
    expect(screen.getByText('The You You Are')).toBeInTheDocument()
  })

  it('HomePage_gives_a_member_the_synopsis_from_the_detail_route', async () => {
    // Arrange — the list route carries no synopsis; the detail route does, for any viewer.
    recently([aWork({ id: 'w1', title: 'Arrival', overview: null })])
    vi.mocked(catalogApi.get).mockResolvedValue(
      aWork({ id: 'w1', title: 'Arrival', overview: 'A linguist is recruited to talk to visitors.' }),
    )

    // Act
    renderWithProviders(<HomePage />)

    // Assert
    expect(await screen.findByText('A linguist is recruited to talk to visitors.')).toBeInTheDocument()
    expect(catalogApi.get).toHaveBeenCalledWith('w1')
  })

  it('HomePage_offers_details_rather_than_play_for_a_title_not_on_disk', async () => {
    recently([aWork({ id: 'w1', title: 'Dune', hasAsset: false })])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('link', { name: 'View details' })).toHaveAttribute('href', '/works/w1')
    expect(screen.queryByRole('link', { name: /^Play/ })).not.toBeInTheDocument()
  })

  it('HomePage_says_the_file_of_the_featured_film_is_missing_as_its_own_page_does', async () => {
    recently([aWork({ id: 'w1', title: 'Dune', hasAsset: false, missingFileCount: 1 })])

    renderWithProviders(<HomePage />)

    const hero = (await screen.findByRole('heading', { name: 'Dune', level: 2 })).closest('section')!
    expect(within(hero).getByText('File missing')).toBeInTheDocument()
    expect(screen.queryByText('Just added')).not.toBeInTheDocument()
    expect(screen.queryByText('Not downloaded')).not.toBeInTheDocument()
  })

  it('HomePage_keeps_the_page_when_only_the_progress_row_fails', async () => {
    recently([aWork({ id: 'w1', title: 'Arrival', hasAsset: true })])
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'a1', workId: 'w1', state: 'Active', primaryVersionId: null, createdAt: '2026-09-01T00:00:00Z', unitIds: ['w1'] },
    ])
    vi.mocked(playbackApi.continueWatching).mockRejectedValue(new ApiError(503, 'playback.unavailable', 'Playback is restarting.'))

    renderWithProviders(<HomePage />)

    // The row says why it is missing; the hero and the rest of the page stay.
    expect(await screen.findByText('Playback is restarting.')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Continue watching' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Arrival', level: 2 })).toBeInTheDocument()
  })

  it('HomePage_welcomes_an_empty_library_with_the_step_this_account_can_take', async () => {
    recently([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('heading', { name: 'Your library is empty' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Request a movie' })).toHaveAttribute('href', '/add')
  })

  it('HomePage_links_an_administrator_with_an_empty_library_to_the_setup_checklist', async () => {
    vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
    recently([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('link', { name: 'Open the setup checklist' })).toHaveAttribute('href', '/console')
  })

  it('HomePage_does_not_offer_to_download_to_an_administrator_of_a_playback_only_installation', async () => {
    vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
    recently([])
    vi.mocked(administrationApi.setup).mockResolvedValue({
      playbackOnly: true,
      playbackOnlyByConfiguration: true,
      complete: false,
      steps: [],
    })

    renderWithProviders(<HomePage />)

    expect(await screen.findByText(/only plays media you already have/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Add a movie' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Add a series' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Open the setup checklist' })).toBeInTheDocument()
  })

  it('HomePage_tells_a_member_the_library_is_not_ready_yet_and_offers_no_checklist', async () => {
    recently([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByText(/the administrator is still setting up the library/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Open the setup checklist' })).not.toBeInTheDocument()
  })

  it('HomePage_reads_only_what_it_shows_however_large_the_library_is', async () => {
    // Arrange — the title it opens on is older than the newest ones, and what is part way through is older still.
    const featured = aWork({ id: 'w1', title: 'Arrival', hasAsset: true, backdropUrl: '/backdrop.jpg' })
    recently([aWork({ id: 'w9', title: 'Newest' })], featured)
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'a1', workId: 'w1', state: 'Active', primaryVersionId: null, createdAt: '2026-09-01T00:00:00Z', unitIds: ['w1'] },
    ])
    vi.mocked(playbackApi.continueWatching).mockResolvedValue([
      {
        workId: 'w0',
        assetId: 'a0',
        unitId: 'w0',
        seasonNumber: null,
        episodeNumber: null,
        episodeTitle: null,
        positionTicks: secondsToTicks(60),
        durationTicks: 0,
        isNextUp: false,
        updatedAt: '2026-09-20T21:00:00Z',
        work: { kind: 'Movie', title: 'Alien', posterSmallUrl: '/alien.jpg', backdropSmallUrl: null },
      },
    ])
    vi.mocked(monitoringApi.calendar).mockResolvedValue([
      {
        id: 't1',
        workId: 's1',
        workTitle: 'Dark',
        kind: 'Episode',
        seasonNumber: 1,
        episodeNumber: 2,
        title: 'Lies',
        airDate: '2026-09-22',
        airDateTime: null,
        monitored: true,
        isMissing: true,
        posterSmallUrl: '/dark.jpg',
      },
    ])

    // Act
    renderWithProviders(<HomePage />)

    // Assert — everything is named and drawn without the list of every title or of every file.
    expect(await screen.findByRole('link', { name: 'Play' })).toHaveAttribute('href', '/watch/a1')
    expect(screen.getByRole('heading', { name: 'Arrival', level: 2 })).toBeInTheDocument()
    expect(screen.getByText('Newest')).toBeInTheDocument()
    expect(await screen.findByRole('link', { name: 'Resume Alien from 1:00' })).toHaveAttribute('href', '/watch/a0')
    const airing = await screen.findByRole('link', { name: /Dark.*Lies/ })
    expect(airing.querySelector('img')).toHaveAttribute('src', '/dark.jpg')
    expect(catalogApi.list).not.toHaveBeenCalled()
    expect(vi.mocked(libraryApi.assets).mock.calls).toEqual([['w1']])
    expect(monitoringApi.calendar).toHaveBeenCalledWith(12)
  })

  it('HomePage_does_not_play_a_file_that_is_missing', async () => {
    recently([aWork({ id: 'w1', title: 'Arrival', hasAsset: true })])
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'a1', workId: 'w1', state: 'Missing', primaryVersionId: null, createdAt: '2026-09-01T00:00:00Z', unitIds: ['w1'] },
    ])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('link', { name: 'View details' })).toBeInTheDocument()
    await waitFor(() => expect(libraryApi.assets).toHaveBeenCalled())
    expect(screen.queryByRole('link', { name: /^Play/ })).not.toBeInTheDocument()
  })

  it('HomePage_names_an_import_lists_titles_in_the_lists_own_order', async () => {
    vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
    recently([aWork({ id: 'w9', title: 'Newest' })])
    const entry = { provider: 'tmdb', kind: 'Movie' as const, year: 2020 }
    vi.mocked(catalogApi.importList).mockResolvedValue({
      enabled: true,
      entries: [
        { ...entry, id: 'e1', externalId: '1', title: 'Heat', workId: 'w2' },
        { ...entry, id: 'e2', externalId: '2', title: 'Not added', workId: null },
        { ...entry, id: 'e3', externalId: '3', title: 'Gone', workId: 'w3' },
        { ...entry, id: 'e4', externalId: '4', title: 'Brazil', workId: 'w1' },
      ],
    } as unknown as Awaited<ReturnType<typeof catalogApi.importList>>)
    vi.mocked(catalogApi.byIds).mockResolvedValue([aWork({ id: 'w1', title: 'Brazil' }), aWork({ id: 'w2', title: 'Heat' })])

    renderWithProviders(<HomePage />)

    const heading = await screen.findByRole('heading', { name: 'Trending' })
    const rail = within(heading.closest('section')!)
    expect(rail.getAllByRole('link', { name: /Heat|Brazil/ }).map((link) => link.getAttribute('href'))).toEqual([
      '/works/w2',
      '/works/w1',
    ])
    expect(vi.mocked(catalogApi.byIds).mock.calls.map(([ids]) => ids)).toEqual([['w1', 'w2', 'w3']])
  })

  it('HomePage_never_asks_a_member_for_the_administrator_only_import_list', async () => {
    recently([aWork({ id: 'w1', title: 'Arrival' })])

    renderWithProviders(<HomePage />)
    await screen.findByRole('heading', { name: 'Arrival', level: 2 })

    expect(catalogApi.importList).not.toHaveBeenCalled()
  })
})
