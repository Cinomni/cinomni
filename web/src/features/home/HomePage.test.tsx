import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, within } from '@testing-library/react'
import { administrationApi, catalogApi, libraryApi, monitoringApi, playbackApi } from '@/api/endpoints'
import { useAuth } from '@/auth/useAuth'
import { ApiError } from '@/lib/api'
import { secondsToTicks } from '@/lib/format'
import { aCurrentUser, aWork, anAuthContext } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { HomePage } from './HomePage'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { setup: vi.fn() },
  catalogApi: { list: vi.fn(), get: vi.fn(), importList: vi.fn() },
  libraryApi: { assets: vi.fn() },
  monitoringApi: { calendar: vi.fn() },
  playbackApi: { continueWatching: vi.fn(), nextUp: vi.fn(), setWatched: vi.fn() },
}))
vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))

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
    vi.mocked(catalogApi.list).mockResolvedValue([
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
    vi.mocked(catalogApi.list).mockResolvedValue([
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
    vi.mocked(catalogApi.list).mockResolvedValue([aWork({ id: 'w1', title: 'Arrival', overview: null })])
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
    vi.mocked(catalogApi.list).mockResolvedValue([aWork({ id: 'w1', title: 'Dune', hasAsset: false })])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('link', { name: 'View details' })).toHaveAttribute('href', '/works/w1')
    expect(screen.queryByRole('link', { name: /^Play/ })).not.toBeInTheDocument()
  })

  it('HomePage_says_the_file_of_the_featured_film_is_missing_as_its_own_page_does', async () => {
    vi.mocked(catalogApi.list).mockResolvedValue([aWork({ id: 'w1', title: 'Dune', hasAsset: false, missingFileCount: 1 })])

    renderWithProviders(<HomePage />)

    const hero = (await screen.findByRole('heading', { name: 'Dune', level: 2 })).closest('section')!
    expect(within(hero).getByText('File missing')).toBeInTheDocument()
    expect(screen.queryByText('Just added')).not.toBeInTheDocument()
    expect(screen.queryByText('Not downloaded')).not.toBeInTheDocument()
  })

  it('HomePage_keeps_the_page_when_only_the_progress_row_fails', async () => {
    vi.mocked(catalogApi.list).mockResolvedValue([aWork({ id: 'w1', title: 'Arrival', hasAsset: true })])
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
    vi.mocked(catalogApi.list).mockResolvedValue([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('heading', { name: 'Your library is empty' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Request a movie' })).toHaveAttribute('href', '/add')
  })

  it('HomePage_links_an_administrator_with_an_empty_library_to_the_setup_checklist', async () => {
    vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
    vi.mocked(catalogApi.list).mockResolvedValue([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByRole('link', { name: 'Open the setup checklist' })).toHaveAttribute('href', '/console')
  })

  it('HomePage_does_not_offer_to_download_to_an_administrator_of_a_playback_only_installation', async () => {
    vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
    vi.mocked(catalogApi.list).mockResolvedValue([])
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
    vi.mocked(catalogApi.list).mockResolvedValue([])

    renderWithProviders(<HomePage />)

    expect(await screen.findByText(/the administrator is still setting up the library/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Open the setup checklist' })).not.toBeInTheDocument()
  })

  it('HomePage_never_asks_a_member_for_the_administrator_only_import_list', async () => {
    vi.mocked(catalogApi.list).mockResolvedValue([aWork({ id: 'w1', title: 'Arrival' })])

    renderWithProviders(<HomePage />)
    await screen.findByRole('heading', { name: 'Arrival', level: 2 })

    expect(catalogApi.importList).not.toHaveBeenCalled()
  })
})
