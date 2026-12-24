import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { catalogApi, libraryApi, monitoringApi, playbackApi } from '@/api/endpoints'
import type { PlaybackProgressView } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { aCurrentUser, aWork, anAuthContext } from '@/test/factories'
import { WorkDetailPage } from './WorkDetailPage'

vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))
vi.mock('@/api/endpoints', () => ({
  catalogApi: { get: vi.fn() },
  libraryApi: { assets: vi.fn(), asset: vi.fn() },
  metadataApi: { refresh: vi.fn(), snapshot: vi.fn(), selectArtwork: vi.fn() },
  monitoringApi: { targetForWork: vi.fn(), setMonitored: vi.fn(), applyPolicy: vi.fn() },
  playbackApi: { resume: vi.fn(), setWatched: vi.fn() },
  decisionApi: { search: vi.fn(), grab: vi.fn() },
  subtitlesApi: { forAsset: vi.fn(), search: vi.fn(), download: vi.fn() },
}))

function signedInAsMember() {
  const value = anAuthContext(aCurrentUser({
      id: 'u-1',
      username: 'someone',
      isAdministrator: false,
      role: 'Member',
      permissions: { canRequest: true, requestsAutoApproved: false, openRequestLimit: null },
    }))
  vi.mocked(useAuth).mockReturnValue(value)
}

const NOT_FOUND_COPY = 'This title could not be found.'

beforeEach(() => {
  signedInAsMember()
  vi.mocked(libraryApi.assets).mockResolvedValue([])
  // The API answers 404 for a work with no target; the page turns that into "not monitored".
  vi.mocked(monitoringApi.targetForWork).mockRejectedValue(
    new ApiError(404, 'monitoring.no_target', 'No target.'),
  )
})

describe('WorkDetailPage', () => {
  it('WorkDetailPage_reports_an_unreachable_api_as_a_failure_not_as_a_missing_title', async () => {
    // Arrange — the catalog is unreachable. Telling the household the film does not exist would be
    // a different, and wrong, statement about their own library.
    vi.mocked(catalogApi.get).mockRejectedValue(
      new ApiError(503, 'catalog.unavailable', 'The catalog is temporarily unavailable.'),
    )

    // Act
    renderWithProviders(<WorkDetailPage />)

    // Assert
    expect(await screen.findByText('This title could not be loaded')).toBeInTheDocument()
    expect(screen.getByText('The catalog is temporarily unavailable.')).toBeInTheDocument()
    expect(screen.queryByText(NOT_FOUND_COPY)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })

  it('WorkDetailPage_still_reports_a_404_as_a_missing_title', async () => {
    // Arrange — a title hidden by a collection this account was not granted answers exactly like one
    // that does not exist, and it must keep doing so: an error state here would confirm it exists.
    vi.mocked(catalogApi.get).mockRejectedValue(new ApiError(404, 'catalog.not_found', 'Not found.'))

    // Act
    renderWithProviders(<WorkDetailPage />)

    // Assert
    expect(await screen.findByText(NOT_FOUND_COPY)).toBeInTheDocument()
    expect(screen.queryByText('This title could not be loaded')).not.toBeInTheDocument()
  })

  it('WorkDetailPage_renders_the_movie_once_the_catalog_answers', async () => {
    // Arrange — the success path, so the two failure branches above are not the only ones pinned.
    vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Movie', title: 'Arrival' }))

    // Act
    renderWithProviders(<WorkDetailPage />)

    // Assert
    expect(await screen.findByText('Arrival')).toBeInTheDocument()
    expect(screen.queryByText(NOT_FOUND_COPY)).not.toBeInTheDocument()
  })

  it('WorkDetailPage_explains_a_missing_file_and_does_not_offer_to_play_it', async () => {
    // Arrange — registered in the library, gone from the disk.
    vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Movie', title: 'Arrival', hasAsset: true }))
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'asset-1', workId: 'work-1', state: 'Missing', primaryVersionId: null, createdAt: '2026-12-01T00:00:00Z', unitIds: ['work-1'] },
    ])
    vi.mocked(libraryApi.asset).mockResolvedValue({
      asset: { id: 'asset-1', workId: 'work-1', state: 'Missing', primaryVersionId: null, createdAt: '2026-12-01T00:00:00Z', unitIds: ['work-1'] },
      targetIds: [], unitIds: ['work-1'], versions: [],
    })

    // Act
    renderWithProviders(<WorkDetailPage />)

    // Assert
    expect(await screen.findByText('The file is missing')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /^Play/ })).not.toBeInTheDocument()
    // It was in the library, so the badge does not say it was never downloaded.
    expect(screen.getByText('File missing')).toBeInTheDocument()
    expect(screen.queryByText('Not downloaded')).not.toBeInTheDocument()
  })
})

describe('WorkDetailPage viewing state', () => {
  function aFilm() {
    vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Movie', title: 'Arrival', hasAsset: true }))
    vi.mocked(libraryApi.assets).mockResolvedValue([
      { id: 'a1', workId: 'work-1', state: 'Active', primaryVersionId: null, createdAt: '2026-09-01T00:00:00Z', unitIds: ['work-1'] },
    ])
  }
  function viewed(overrides: Partial<PlaybackProgressView>): PlaybackProgressView {
    return {
      assetId: 'a1',
      positionTicks: 0,
      played: false,
      playCount: 1,
      unitId: null,
      durationTicks: 0,
      workId: 'work-1',
      updatedAt: null,
      resumable: false,
      finishedAt: null,
      ...overrides,
    }
  }

  it('says Play again, with a Watched badge, never Resume, for a film the viewer has finished', async () => {
    aFilm()
    vi.mocked(playbackApi.resume).mockResolvedValue(viewed({ played: true, positionTicks: 50_000_000_000 }))

    renderWithProviders(<WorkDetailPage />)

    expect(await screen.findByRole('link', { name: 'Play again' })).toHaveAttribute('href', '/watch/a1')
    expect(screen.getByText('Watched')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Resume/ })).not.toBeInTheDocument()
  })

  it('offers Resume and Start from the beginning where the server says the position is worth resuming', async () => {
    aFilm()
    vi.mocked(playbackApi.resume).mockResolvedValue(viewed({ resumable: true, positionTicks: 600_000_000 }))

    renderWithProviders(<WorkDetailPage />)

    expect(await screen.findByRole('link', { name: 'Resume · 1:00' })).toHaveAttribute('href', '/watch/a1')
    expect(screen.getByRole('link', { name: 'Start from the beginning' })).toHaveAttribute('href', '/watch/a1?start=0')
  })

  it('does not call a ten-second position a resume, because the server did not', async () => {
    aFilm()
    vi.mocked(playbackApi.resume).mockResolvedValue(viewed({ resumable: false, positionTicks: 100_000_000 }))

    renderWithProviders(<WorkDetailPage />)

    expect(await screen.findByRole('link', { name: 'Play' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Start from the beginning' })).not.toBeInTheDocument()
  })

  it('lets a member who is not an administrator mark the film watched', async () => {
    aFilm()
    vi.mocked(playbackApi.resume).mockResolvedValue(undefined)
    vi.mocked(playbackApi.setWatched).mockResolvedValue(viewed({ played: true }))
    const user = userEvent.setup()

    renderWithProviders(<WorkDetailPage />)
    await user.click(await screen.findByRole('button', { name: 'More actions for Arrival' }))
    await user.click(screen.getByRole('menuitem', { name: 'Mark as watched' }))

    expect(playbackApi.setWatched).toHaveBeenCalledWith('a1', true)
  })
})
