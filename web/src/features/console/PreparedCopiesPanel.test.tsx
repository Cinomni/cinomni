import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { playbackApi } from '@/api/endpoints'
import type { PreparedCopy, PreparedCopyReport } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { PreparedCopiesPanel } from './PreparedCopiesPanel'

vi.mock('@/api/endpoints', () => ({
  playbackApi: {
    preparedCopies: vi.fn(),
    removePreparedCopy: vi.fn(),
  },
}))

const GB = 1024 ** 3

function aCopy(overrides: Partial<PreparedCopy> = {}): PreparedCopy {
  return {
    id: 'copy-1',
    assetId: 'asset-1',
    title: 'Arrival (2016)',
    versionId: 'version-1',
    audioStreamIndex: 1,
    state: 'Ready',
    reason: 'converting it here ran at 0.65x real time, and playing it needs 0.9x',
    failure: null,
    durationSeconds: 7000,
    preparedSeconds: 7000,
    speed: 0.65,
    remainingSeconds: null,
    sizeBytes: 5 * GB,
    requestedAt: '2026-12-09T20:00:00Z',
    completedAt: '2026-12-09T23:00:00Z',
    lastPlayedAt: null,
    ...overrides,
  }
}

function aReport(copies: PreparedCopy[], overrides: Partial<PreparedCopyReport> = {}): PreparedCopyReport {
  return { enabled: true, spaceBytes: 100 * GB, usedBytes: 5 * GB, copies, ...overrides }
}

beforeEach(() => {
  vi.mocked(playbackApi.preparedCopies).mockReset()
  vi.mocked(playbackApi.removePreparedCopy).mockReset()
})

describe('PreparedCopiesPanel', () => {
  it('PreparedCopiesPanel_shows_the_space_used_and_how_far_each_copy_has_got', async () => {
    // Arrange — one ready, one being made, one that failed.
    vi.mocked(playbackApi.preparedCopies).mockResolvedValue(
      aReport([
        aCopy(),
        aCopy({
          id: 'copy-2',
          title: 'Dune (2021)',
          state: 'Preparing',
          preparedSeconds: 3500,
          sizeBytes: null,
          remainingSeconds: 4800,
          completedAt: null,
        }),
        aCopy({ id: 'copy-3', title: 'Heat (1995)', state: 'Failed', failure: 'There was not enough room for it.' }),
      ]),
    )

    // Act
    renderWithProviders(<PreparedCopiesPanel />)

    // Assert
    expect(await screen.findByText('5.0 GB of 100 GB used')).toBeInTheDocument()
    expect(screen.getByText('Arrival (2016)')).toBeInTheDocument()
    expect(screen.getByText(/^5\.0 GB · ready since .* · not played yet$/)).toBeInTheDocument()
    expect(screen.getByText('50% converted · 0.65× real time · ready in about 1 h 20 min')).toBeInTheDocument()
    expect(screen.getByText('There was not enough room for it.')).toBeInTheDocument()
    // The one being made cannot be removed from under the worker; the others can.
    expect(screen.queryByRole('button', { name: 'Remove the copy of Dune (2021)' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Remove the copy of Arrival (2016)' })).toBeInTheDocument()
  })

  it('PreparedCopiesPanel_removes_a_copy_and_reads_the_list_again', async () => {
    // Arrange
    vi.mocked(playbackApi.preparedCopies).mockResolvedValueOnce(aReport([aCopy()]))
    vi.mocked(playbackApi.preparedCopies).mockResolvedValue(aReport([], { usedBytes: 0 }))
    vi.mocked(playbackApi.removePreparedCopy).mockResolvedValue(undefined)

    // Act
    renderWithProviders(<PreparedCopiesPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Remove the copy of Arrival (2016)' }))

    // Assert
    await waitFor(() => expect(playbackApi.removePreparedCopy).toHaveBeenCalledWith('copy-1'))
    expect(await screen.findByText('No copy has been needed yet.')).toBeInTheDocument()
  })

  it('PreparedCopiesPanel_says_why_a_removal_was_refused', async () => {
    // Arrange — it started being made between the read and the click.
    vi.mocked(playbackApi.preparedCopies).mockResolvedValue(aReport([aCopy()]))
    vi.mocked(playbackApi.removePreparedCopy).mockRejectedValue(
      new ApiError(409, 'playback.prepared_copy_busy', 'This copy is being prepared right now.'),
    )

    // Act
    renderWithProviders(<PreparedCopiesPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Remove the copy of Arrival (2016)' }))

    // Assert
    expect(await screen.findByText('This copy is being prepared right now.')).toBeInTheDocument()
  })

  it('PreparedCopiesPanel_says_when_copies_are_turned_off_and_names_a_file_the_library_lost', async () => {
    // Arrange
    vi.mocked(playbackApi.preparedCopies).mockResolvedValue(aReport([aCopy({ title: null })], { enabled: false }))

    // Act
    renderWithProviders(<PreparedCopiesPanel />)

    // Assert
    expect(await screen.findByText(/turned off: nothing new is prepared/)).toBeInTheDocument()
    expect(screen.getByText('A file no longer in the library')).toBeInTheDocument()
  })
})
