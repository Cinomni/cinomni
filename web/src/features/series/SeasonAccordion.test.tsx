import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { catalogApi, monitoringApi, playbackApi } from '@/api/endpoints'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import type { MediaAssetSummary, PlaybackProgressView } from '@/api/types'
import { aSeason, aTarget, anEpisode } from '@/test/factories'
import { SeasonAccordion } from './SeasonAccordion'
import type { SeasonWithTargets } from './useSeries'

vi.mock('@/api/endpoints', () => ({
  catalogApi: { episodes: vi.fn() },
  monitoringApi: { setMonitored: vi.fn(), setSubtreeMonitored: vi.fn(), searchSeason: vi.fn() },
  playbackApi: { progressFor: vi.fn(), setWatched: vi.fn(), setWatchedMany: vi.fn() },
  libraryApi: { assets: vi.fn() },
}))

const season: SeasonWithTargets = {
  season: aSeason({ number: 3, availableEpisodeCount: 1 }),
  target: aTarget({ id: 'season-target', kind: 'Season', seasonNumber: 3, missingCount: 1, totalCount: 2 }),
  targetByEpisodeId: new Map(),
}

beforeEach(() => {
  vi.mocked(catalogApi.episodes).mockResolvedValue([
    anEpisode({ id: 'e1', seasonNumber: 3, number: 1, title: 'The Target' }),
    anEpisode({ id: 'e2', seasonNumber: 3, number: 2, title: 'The Detail' }),
  ])
  vi.mocked(playbackApi.progressFor).mockResolvedValue([])
  vi.mocked(monitoringApi.searchSeason).mockResolvedValue(undefined)
})

describe('SeasonAccordion', () => {
  it('SeasonAccordion_expands_and_loads_episodes_lazily', async () => {
    // Arrange — a collapsed season. A show with twenty of these must not fetch them all up front.
    const user = userEvent.setup()
    renderWithProviders(<SeasonAccordion workId="work-1" season={season} canManage={false} />)

    // Assert — nothing is requested while it is closed.
    expect(catalogApi.episodes).not.toHaveBeenCalled()
    expect(screen.queryByText('The Target')).not.toBeInTheDocument()

    // Act
    await user.click(screen.getByRole('button', { name: /Season 3/ }))

    // Assert — the episodes arrive, and only this season's were asked for.
    expect(await screen.findByText('The Target')).toBeInTheDocument()
    expect(screen.getByText('The Detail')).toBeInTheDocument()
    await waitFor(() => expect(catalogApi.episodes).toHaveBeenCalledTimes(1))
    expect(catalogApi.episodes).toHaveBeenCalledWith('work-1', 3)
  })

  it('reports the season rollup in the header before it is opened', () => {
    renderWithProviders(<SeasonAccordion workId="work-1" season={season} canManage={false} />)

    expect(screen.getByText('1 of 2 in library')).toBeInTheDocument()
    expect(screen.getByText('1 missing')).toBeInTheDocument()
  })

  it('says how many files of the season are missing', () => {
    renderWithProviders(
      <SeasonAccordion
        workId="work-1"
        season={{ ...season, season: aSeason({ number: 1, episodeCount: 14, availableEpisodeCount: 12, missingFileCount: 2 }) }}
        canManage={false}
      />,
    )

    expect(screen.getByText('12 of 14 in library · 2 files missing')).toBeInTheDocument()
  })

  it('counts what can be played even when nothing about the season is monitored', () => {
    // Arrange — a series adopted from a folder: there is no target, and one of its files is off the disk.
    renderWithProviders(
      <SeasonAccordion
        workId="work-1"
        season={{
          season: aSeason({ number: 1, episodeCount: 14, availableEpisodeCount: 13 }),
          target: null,
          targetByEpisodeId: new Map(),
        }}
        canManage={false}
      />,
    )

    expect(screen.getByText('13 of 14 in library')).toBeInTheDocument()
  })

  it('offers no monitoring or search control to a regular account', () => {
    renderWithProviders(<SeasonAccordion workId="work-1" season={season} canManage={false} />)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Search Season 3/ })).not.toBeInTheDocument()
  })

  it('SeasonAccordion_explains_a_refused_monitoring_toggle_instead_of_letting_the_switch_snap_back', async () => {
    // Arrange — the toggle is refused server-side. The switch reverts on the next read either way,
    // so without a reason on screen the operator only sees their click being undone.
    const user = userEvent.setup()
    vi.mocked(monitoringApi.setSubtreeMonitored).mockRejectedValue(
      new ApiError(409, 'monitoring.locked', 'This season is locked while a policy is being applied.'),
    )
    renderWithProviders(<SeasonAccordion workId="work-1" season={season} canManage />)

    // Act
    await user.click(screen.getByRole('switch', { name: 'Monitor Season 3 and its episodes' }))

    // Assert
    expect(await screen.findByRole('alert')).toHaveTextContent('This season is locked while a policy is being applied.')
  })

  it('SeasonAccordion_gives_a_failed_episode_load_a_reason_and_a_retry', async () => {
    // Arrange — a failed episode read used to be the same grey sentence as "none have been synced",
    // and only one of the two is worth retrying.
    const user = userEvent.setup()
    vi.mocked(catalogApi.episodes).mockRejectedValue(
      new ApiError(500, 'catalog.episodes_failed', 'The episodes could not be read.'),
    )
    renderWithProviders(<SeasonAccordion workId="work-1" season={season} canManage={false} />)

    // Act
    await user.click(screen.getByRole('button', { name: /Season 3/ }))

    // Assert
    expect(await screen.findByText('The episodes could not be read.')).toBeInTheDocument()
    expect(screen.queryByText(/No episodes have been synced/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Retry/ })).toBeInTheDocument()
  })
})

function anAsset(id: string, unitId: string): MediaAssetSummary {
  return {
    id,
    workId: 'work-1',
    state: 'Active',
    primaryVersionId: null,
    createdAt: '2026-09-01T00:00:00Z',
    unitIds: [unitId],
  }
}

function aView(assetId: string, overrides: Partial<PlaybackProgressView> = {}): PlaybackProgressView {
  return {
    assetId,
    positionTicks: 0,
    played: false,
    playCount: 0,
    unitId: null,
    durationTicks: 0,
    workId: 'work-1',
    updatedAt: null,
    resumable: false,
    finishedAt: null,
    ...overrides,
  }
}

const files = new Map([
  ['e1', anAsset('a1', 'e1')],
  ['e2', anAsset('a2', 'e2')],
])

describe('SeasonAccordion marks', () => {
  it('lets any viewer mark the whole season, and shows the ticks before the server answers', async () => {
    const user = userEvent.setup()
    let answer: (views: PlaybackProgressView[]) => void = () => undefined
    vi.mocked(playbackApi.setWatchedMany).mockReturnValue(new Promise((resolve) => (answer = resolve)))
    renderWithProviders(
      <SeasonAccordion workId="work-1" season={season} assetByUnit={files} canManage={false} defaultOpen />,
    )
    await screen.findByText('The Target')
    expect(screen.queryByText(/— watched/)).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Actions for Season 3' }))
    await user.click(screen.getByRole('menuitem', { name: 'Mark Season 3 as watched' }))

    expect(playbackApi.setWatchedMany).toHaveBeenCalledWith(['a1', 'a2'], true)
    expect(await screen.findAllByText(/— watched/)).toHaveLength(2)
    answer([aView('a1', { played: true }), aView('a2', { played: true })])
  })

  it('puts the ticks back and says why when the server refuses', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.setWatchedMany).mockRejectedValue(
      new ApiError(500, 'server', 'The marks could not be saved.'),
    )
    renderWithProviders(
      <SeasonAccordion workId="work-1" season={season} assetByUnit={files} canManage={false} defaultOpen />,
    )
    await screen.findByText('The Target')

    await user.click(screen.getByRole('button', { name: 'Actions for Season 3' }))
    await user.click(screen.getByRole('menuitem', { name: 'Mark Season 3 as watched' }))

    expect(await screen.findByText('The marks could not be saved.')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText(/— watched/)).not.toBeInTheDocument())
  })

  it('offers to mark a season unwatched only once something in it is watched', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.progressFor).mockResolvedValue([aView('a1', { played: true })])
    renderWithProviders(
      <SeasonAccordion workId="work-1" season={season} assetByUnit={files} canManage={false} defaultOpen />,
    )
    await screen.findByText('The Target')
    await screen.findAllByText(/— watched/)

    await user.click(screen.getByRole('button', { name: 'Actions for Season 3' }))

    expect(screen.getByRole('menuitem', { name: 'Mark Season 3 as unwatched' })).toBeEnabled()
    expect(screen.getByRole('menuitem', { name: 'Mark Season 3 as watched' })).toBeEnabled()
  })

  it('marks one episode from its own menu, for a viewer who is not an administrator', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.setWatched).mockResolvedValue(aView('a2', { played: true }))
    renderWithProviders(
      <SeasonAccordion workId="work-1" season={season} assetByUnit={files} canManage={false} defaultOpen />,
    )
    await screen.findByText('The Detail')

    await user.click(screen.getByRole('button', { name: 'Actions for S03E02' }))
    await user.click(screen.getByRole('menuitem', { name: 'Mark as watched' }))

    expect(playbackApi.setWatched).toHaveBeenCalledWith('a2', true)
  })

  it('offers Start from the beginning for an episode part way through, and Play again for a finished one', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.progressFor).mockResolvedValue([
      aView('a1', { resumable: true, positionTicks: 3_000_000_000, durationTicks: 6_000_000_000 }),
      aView('a2', { played: true }),
    ])
    renderWithProviders(
      <SeasonAccordion workId="work-1" season={season} assetByUnit={files} canManage={false} defaultOpen />,
    )
    await screen.findByRole('progressbar', { name: 'S03E01 progress' })

    expect(screen.getByRole('button', { name: 'Play S03E02 again' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Actions for S03E01' }))
    expect(screen.getByRole('menuitem', { name: 'Start from the beginning' })).toBeInTheDocument()
  })
})
