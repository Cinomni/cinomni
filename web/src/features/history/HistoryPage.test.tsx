import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { catalogApi, playbackApi } from '@/api/endpoints'
import type { HistoryEntry } from '@/api/types'
import { ApiError } from '@/lib/api'
import { aWork } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { HistoryPage } from './HistoryPage'

vi.mock('@/api/endpoints', () => ({
  catalogApi: { byIds: vi.fn() },
  playbackApi: { history: vi.fn(), removeFromHistory: vi.fn() },
}))

function anEntry(overrides: Partial<HistoryEntry> = {}): HistoryEntry {
  return {
    assetId: 'a1',
    workId: 'w1',
    unitId: null,
    seasonNumber: null,
    episodeNumber: null,
    episodeTitle: null,
    played: true,
    resumable: false,
    positionTicks: 0,
    durationTicks: 0,
    playCount: 1,
    watchedAt: new Date().toISOString(),
    ...overrides,
  }
}

beforeEach(() => {
  vi.mocked(catalogApi.byIds).mockResolvedValue([
    aWork({ id: 'w1', title: 'Arrival' }),
    aWork({ id: 'w2', kind: 'Series', title: 'Dark' }),
  ])
  vi.mocked(playbackApi.removeFromHistory).mockResolvedValue(undefined)
})

describe('HistoryPage', () => {
  it('lists what was watched, naming the episode, newest first', async () => {
    vi.mocked(playbackApi.history).mockResolvedValue({
      entries: [
        anEntry({
          assetId: 'a2',
          workId: 'w2',
          seasonNumber: 2,
          episodeNumber: 3,
          episodeTitle: 'Lies',
          played: false,
          resumable: true,
          positionTicks: 6_000_000_000,
        }),
        anEntry({ playCount: 3 }),
      ],
      nextCursor: null,
    })

    renderWithProviders(<HistoryPage />)

    expect(await screen.findByRole('link', { name: 'Dark · S02E03' })).toHaveAttribute('href', '/series/w2')
    expect(vi.mocked(catalogApi.byIds).mock.calls.map(([ids]) => ids)).toEqual([['w1', 'w2']]) // only what is listed
    expect(screen.getByText('Lies')).toBeInTheDocument()
    expect(screen.getByText('At 10:00')).toBeInTheDocument()
    expect(screen.getByText('Watched 3 times')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Play again Arrival' })).toHaveAttribute('href', '/watch/a1')
  })

  it('has an empty state that says what fills the page', async () => {
    vi.mocked(playbackApi.history).mockResolvedValue({ entries: [], nextCursor: null })

    renderWithProviders(<HistoryPage />)

    expect(await screen.findByText('Nothing watched yet')).toBeInTheDocument()
  })

  it('says why it failed and lets the viewer try again', async () => {
    vi.mocked(playbackApi.history).mockRejectedValue(
      new ApiError(503, 'playback.unavailable', 'Playback is restarting.'),
    )

    renderWithProviders(<HistoryPage />)

    expect(await screen.findByText('Playback is restarting.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })

  it('asks before removing an entry, then removes only that one', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.history).mockResolvedValue({ entries: [anEntry()], nextCursor: null })
    renderWithProviders(<HistoryPage />)

    await user.click(await screen.findByRole('button', { name: 'Remove Arrival from your history' }))
    expect(playbackApi.removeFromHistory).not.toHaveBeenCalled()
    await user.click(await screen.findByRole('button', { name: 'Remove' }))

    await waitFor(() => expect(playbackApi.removeFromHistory).toHaveBeenCalledWith(['a1']))
  })

  it('loads older entries a page at a time from the cursor the server gave', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.history)
      .mockResolvedValueOnce({ entries: [anEntry()], nextCursor: 'c1' })
      .mockResolvedValueOnce({ entries: [anEntry({ assetId: 'a9', workId: 'w2' })], nextCursor: null })
    renderWithProviders(<HistoryPage />)

    await user.click(await screen.findByRole('button', { name: 'Show older' }))

    expect(await screen.findByRole('link', { name: 'Play again Dark' })).toBeInTheDocument()
    expect(vi.mocked(playbackApi.history).mock.calls[1]?.[0]).toBe('c1')
    expect(screen.queryByRole('button', { name: 'Show older' })).not.toBeInTheDocument()
  })
})
