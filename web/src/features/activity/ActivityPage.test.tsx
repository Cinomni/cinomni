import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { acquisitionApi, catalogApi, downloadsApi, monitoringApi } from '@/api/endpoints'
import type { AcquisitionIntentSummary, DownloadTaskSummary, IntentState, MonitoredTarget, Work } from '@/api/types'
import { ApiError } from '@/lib/api'
import { aWork } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { ActivityPage } from './ActivityPage'

vi.mock('@/api/endpoints', () => ({
  acquisitionApi: { intents: vi.fn(), intentsPage: vi.fn(), intentsByIds: vi.fn(), intent: vi.fn() },
  catalogApi: { list: vi.fn(), byIds: vi.fn() },
  monitoringApi: { targets: vi.fn(), targetsByIds: vi.fn() },
  downloadsApi: {
    list: vi.fn().mockResolvedValue([]),
    tunnel: vi.fn().mockRejectedValue(new Error('not needed')),
    waiting: vi.fn().mockResolvedValue([]),
  },
}))

function aTransfer(overrides: Partial<DownloadTaskSummary> = {}): DownloadTaskSummary {
  return {
    id: 'task-1',
    infoHash: 'abc',
    name: 'Arrival.2016.2160p.WEB-DL',
    state: 'Downloading',
    progress: 0.4,
    downloadRate: 2 * 1024 * 1024,
    uploadRate: 512 * 1024,
    numPeers: 30,
    numSeeds: 12,
    networkHeld: false,
    intentIds: [],
    ...overrides,
  }
}

function anIntent(id: string, workId: string, state: IntentState): AcquisitionIntentSummary {
  return { id, targetId: `t-${id}`, workId, state, attemptCount: 1, maxAttempts: 3, selectedReleaseGuid: null }
}

/** Answers for these titles as the server does: only the ones asked for. */
function titlesAre(...works: Work[]) {
  vi.mocked(catalogApi.byIds).mockImplementation((ids) => Promise.resolve(works.filter((work) => ids.includes(work.id))))
}

/** Answers for these goals as the server does: a page of the states asked for, or the ones with these ids. */
function goalsAre(...goals: AcquisitionIntentSummary[]) {
  vi.mocked(acquisitionApi.intentsPage).mockImplementation((states, offset, limit) => {
    const matching = goals.filter((goal) => states.includes(goal.state))
    return Promise.resolve({ items: matching.slice(offset, offset + limit), total: matching.length, offset, limit })
  })
  vi.mocked(acquisitionApi.intentsByIds).mockImplementation((ids) =>
    Promise.resolve(goals.filter((goal) => ids.includes(goal.id))),
  )
}

beforeEach(() => {
  titlesAre()
  goalsAre()
  vi.mocked(monitoringApi.targetsByIds).mockResolvedValue([])
  vi.mocked(downloadsApi.list).mockResolvedValue([])
  vi.mocked(downloadsApi.waiting).mockResolvedValue([])
})

describe('ActivityPage', () => {
  it('ActivityPage_puts_what_needs_a_person_first_and_names_each_stage_in_words', async () => {
    // Arrange
    titlesAre(
      aWork({ id: 'w1', title: 'Arrival' }),
      aWork({ id: 'w2', title: 'Dune' }),
      aWork({ id: 'w3', title: 'Heat' }),
    )
    goalsAre(
      anIntent('i1', 'w1', 'Downloading'),
      anIntent('i2', 'w2', 'Exhausted'),
      anIntent('i3', 'w3', 'Available'),
    )

    // Act
    renderWithProviders(<ActivityPage />)

    // Assert — the exhausted title leads, explained, and the pipeline says where it stopped.
    const headings = await screen.findAllByRole('heading', { level: 2 })
    expect(headings.map((heading) => heading.textContent)).toEqual(['Needs attention', 'In progress', 'Done'])
    const attention = screen.getByRole('region', { name: 'Needs attention' })
    expect(within(attention).getByText('Dune')).toBeInTheDocument()
    expect(within(attention).getByText('No acceptable release found')).toBeInTheDocument()
    expect(within(attention).getByText('Stopped at Search')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'In progress' })).getByText('Download in progress')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Done' })).getByText('All stages complete')).toBeInTheDocument()
  })

  it('ActivityPage_shows_a_transfer_under_the_title_it_serves_with_its_live_figures', async () => {
    // Arrange
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    goalsAre(anIntent('i1', 'w1', 'Downloading'))
    vi.mocked(downloadsApi.list).mockResolvedValue([aTransfer({ intentIds: ['i1'] })])

    // Act
    renderWithProviders(<ActivityPage />)

    // Assert — the torrent sits inside the title's row, not in a separate list.
    const transfers = within(await screen.findByRole('list', { name: 'Transfers for Arrival' }))
    expect(transfers.getByText('Arrival.2016.2160p.WEB-DL')).toBeInTheDocument()
    expect(transfers.getByText('40%')).toBeInTheDocument()
    expect(transfers.getByText('↓ 2.0 MB/s')).toBeInTheDocument()
    expect(transfers.getByText('↑ 512 KB/s')).toBeInTheDocument()
    expect(transfers.getByText('12 · 30')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Other transfers' })).not.toBeInTheDocument()
  })

  it('ActivityPage_says_so_when_a_downloading_title_has_no_torrent_behind_it', async () => {
    // Arrange — the goal still says Downloading, but its torrent was removed from the client.
    titlesAre(aWork({ id: 'w1', title: 'Big Buck Bunny' }))
    goalsAre(anIntent('i1', 'w1', 'Downloading'))
    vi.mocked(downloadsApi.list).mockResolvedValue([])

    // Act
    renderWithProviders(<ActivityPage />)

    // Assert
    expect(await screen.findByText(/No torrent is running for this title/)).toBeInTheDocument()
  })

  it('ActivityPage_keeps_a_transfer_no_listed_title_claims_reachable', async () => {
    // Arrange — a torrent whose goal is not in the list must not simply vanish from the operator's view.
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    goalsAre(anIntent('i1', 'w1', 'Searching'))
    vi.mocked(downloadsApi.list).mockResolvedValue([aTransfer({ name: 'Heat.1995.1080p', intentIds: ['gone'] })])

    // Act
    renderWithProviders(<ActivityPage />)

    // Assert
    const other = within(await screen.findByRole('region', { name: 'Other transfers' }))
    expect(other.getByText('Heat.1995.1080p')).toBeInTheDocument()
  })

  it('ActivityPage_leaves_out_a_group_with_nothing_in_it', async () => {
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    goalsAre(anIntent('i1', 'w1', 'Searching'))

    renderWithProviders(<ActivityPage />)

    expect(await screen.findByRole('heading', { name: 'In progress' })).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Needs attention' })).not.toBeInTheDocument()
  })

  it('ActivityPage_says_on_a_goals_row_why_its_release_has_not_started_and_when_it_is_tried_again', async () => {
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    goalsAre(anIntent('i1', 'w1', 'CandidateSelected'))
    vi.mocked(downloadsApi.waiting).mockResolvedValue([
      {
        attemptId: 'a1',
        intentId: 'i1',
        workId: 'w1',
        failure: { reason: 'The engine is not running.', class: 'Environment', code: 'downloads.engine_unavailable' },
        since: new Date(Date.now() - 20 * 60_000).toISOString(),
        tries: 4,
        nextTryAt: new Date(Date.now() + 8 * 60_000).toISOString(),
      },
    ])

    renderWithProviders(<ActivityPage />)

    // Under its goal's row, not in a list of its own.
    expect(await screen.findByText(/Not started: The download engine is not available/)).toBeInTheDocument()
    expect(screen.getByText(/tried 4 times/)).toBeInTheDocument()
    expect(screen.getByText(/Next try in 8 min/)).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Waiting to start' })).not.toBeInTheDocument()
  })

  it('ActivityPage_shows_under_a_goal_what_went_wrong_and_what_it_does_next', async () => {
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    goalsAre(
      {
        ...anIntent('i1', 'w1', 'Searching'),
        lastFailure: { reason: 'x', class: 'Provider', code: 'downloads.indexer_unavailable', at: new Date().toISOString() },
        nextAction: 'Search',
        nextActionAt: new Date(Date.now() + 15 * 60_000).toISOString(),
      },
    )

    renderWithProviders(<ActivityPage />)

    expect(await screen.findByText('An indexer')).toBeInTheDocument()
    expect(screen.getByText('The indexer could not be reached to fetch the release')).toBeInTheDocument()
    expect(screen.getByText(/Search again in 15 min/)).toBeInTheDocument()
  })

  it('ActivityPage_lists_a_wait_whose_goal_is_not_listed_so_it_is_not_lost', async () => {
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    vi.mocked(downloadsApi.waiting).mockResolvedValue([
      {
        attemptId: 'a1',
        intentId: 'gone',
        workId: 'w1',
        failure: { reason: 'x', class: 'Environment', code: 'downloads.engine_unavailable' },
        since: new Date(Date.now() - 60_000).toISOString(),
        tries: 1,
        nextTryAt: null,
      },
    ])

    renderWithProviders(<ActivityPage />)

    const waiting = within(await screen.findByRole('region', { name: 'Waiting to start' }))
    expect(waiting.getByText('Arrival')).toBeInTheDocument()
    expect(waiting.getByText(/tried 1 time\./)).toBeInTheDocument()
  })

  it('ActivityPage_reads_a_page_of_each_group_and_only_the_titles_on_it', async () => {
    // Arrange — sixty finished goals: the page shows how many there are, and the newest fifty of them.
    const user = userEvent.setup()
    const done = Array.from({ length: 60 }, (_, i) => anIntent(`i${100 + i}`, `w${100 + i}`, 'Available'))
    goalsAre(...done, anIntent('i1', 'w1', 'Searching'))
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }), ...done.map((goal, i) => aWork({ id: goal.workId, title: `Film ${i}` })))
    vi.mocked(monitoringApi.targetsByIds).mockResolvedValue([
      { id: 't-i1', workId: 'w1', kind: 'Season', seasonNumber: 2 } as MonitoredTarget,
    ])

    // Act
    renderWithProviders(<ActivityPage />)
    const region = within(await screen.findByRole('region', { name: 'Done' }))
    expect(await region.findByText('Film 0')).toBeInTheDocument()

    // Assert
    expect(region.getByText('60')).toBeInTheDocument()
    expect(region.getAllByRole('button', { name: /^Attempts/ })).toHaveLength(50)
    expect(await screen.findByText('Season 2')).toBeInTheDocument()
    await user.click(region.getByRole('button', { name: /Show older/ }))
    expect(await region.findByText('Film 59')).toBeInTheDocument()
    expect(region.getAllByRole('button', { name: /^Attempts/ })).toHaveLength(60)
    expect(region.queryByRole('button', { name: /Show older/ })).not.toBeInTheDocument()
    expect(catalogApi.list).not.toHaveBeenCalled()
    expect(acquisitionApi.intents).not.toHaveBeenCalled()
    expect(monitoringApi.targets).not.toHaveBeenCalled()
    expect(Math.max(...vi.mocked(catalogApi.byIds).mock.calls.map(([ids]) => ids.length))).toBeLessThanOrEqual(100)
  })

  it('ActivityPage_keeps_a_transfer_under_its_goal_when_that_goal_is_older_than_the_page', async () => {
    const done = Array.from({ length: 60 }, (_, i) => anIntent(`i${100 + i}`, 'w1', 'Available'))
    goalsAre(...done)
    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    vi.mocked(downloadsApi.list).mockResolvedValue([aTransfer({ state: 'Seeding', intentIds: ['i159'] })])

    renderWithProviders(<ActivityPage />)

    const region = within(await screen.findByRole('region', { name: 'Done' }))
    expect(await region.findByRole('list', { name: 'Transfers for Arrival' })).toBeInTheDocument()
    expect(region.getAllByRole('button', { name: /^Attempts/ })).toHaveLength(51)
    expect(screen.queryByRole('region', { name: 'Other transfers' })).not.toBeInTheDocument()
    expect(vi.mocked(acquisitionApi.intentsByIds).mock.calls.map(([ids]) => ids)).toEqual([['i159']])
  })

  it('ActivityPage_does_not_call_a_title_unknown_while_its_name_is_still_on_the_way', async () => {
    let answer: (works: Work[]) => void = () => {}
    vi.mocked(catalogApi.byIds).mockReturnValue(new Promise((resolve) => (answer = resolve)))
    goalsAre(anIntent('i1', 'w1', 'Searching'), anIntent('i2', 'removed', 'Searching'))

    renderWithProviders(<ActivityPage />)

    expect(await screen.findAllByRole('link', { name: 'Loading title' })).toHaveLength(2)
    expect(screen.queryByText('Unknown title')).not.toBeInTheDocument()
    answer([aWork({ id: 'w1', title: 'Arrival' })])
    expect(await screen.findByRole('link', { name: 'Arrival' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Unknown title' })).toBeInTheDocument()
  })

  it('ActivityPage_says_which_read_failed_and_tries_it_again', async () => {
    const user = userEvent.setup()
    goalsAre(anIntent('i1', 'w1', 'Searching'))
    vi.mocked(catalogApi.byIds).mockRejectedValue(new ApiError(503, 'catalog.unavailable', 'The catalogue is restarting.'))
    renderWithProviders(<ActivityPage />)
    expect(await screen.findByText('Could not load titles')).toBeInTheDocument()

    titlesAre(aWork({ id: 'w1', title: 'Arrival' }))
    await user.click(screen.getByRole('button', { name: 'Retry' }))

    expect(await screen.findByRole('link', { name: 'Arrival' })).toBeInTheDocument()
  })
})
