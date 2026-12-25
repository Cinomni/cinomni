import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { StorageReport } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { StorageCard } from './StorageCard'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { storage: vi.fn(), refreshStorage: vi.fn(), recycle: vi.fn(), purgeRecycle: vi.fn() },
}))

function aReport(overrides: Partial<StorageReport> = {}): StorageReport {
  return {
    generatedAt: '2026-07-30T10:00:00Z',
    floorBytes: 1_000_000,
    simulationActive: false,
    scan: { running: false, runningSince: null, lastCompletedAt: '2026-07-30T09:00:00Z', complete: true, hardlinksDetected: true },
    areas: [
      {
        area: 'library',
        label: 'Library',
        state: 'Low',
        freeBytes: 500,
        totalBytes: 10_000,
        floorBytes: 1_000_000,
        sampledAt: '2026-07-30T10:00:00Z',
        writesPaused: true,
        pausedSince: null,
        recoveredAt: null,
        simulated: false,
        usage: { logicalBytes: 4096, physicalBytes: 2048, files: 3 },
      },
    ],
    recycle: { present: true, files: 2, logicalBytes: 300, physicalBytes: 300, oldestAt: '2026-01-01T00:00:00Z' },
    preparedCopies: { copies: 0, bytes: 0 },
    totals: { logicalBytes: 4396, physicalBytes: 2348 },
    ...overrides,
  }
}

beforeEach(() => {
  vi.mocked(administrationApi.storage).mockResolvedValue(aReport())
  vi.mocked(administrationApi.refreshStorage).mockResolvedValue({ running: true })
})

describe('StorageCard', () => {
  it('StorageCard_tells_a_low_area_why_writes_stopped_and_what_to_do', async () => {
    renderWithProviders(<StorageCard />)

    expect(await screen.findByText('Low on space')).toBeInTheDocument()
    expect(screen.getByText(/Backups to this volume are refused/)).toBeInTheDocument()
    expect(screen.getByText(/Cinomni holds 4\.0 KB \(2\.0 KB on disk\) in 3 files/)).toBeInTheDocument()
  })

  it('StorageCard_asks_for_a_new_measurement_on_request', async () => {
    const user = userEvent.setup()
    renderWithProviders(<StorageCard />)

    await user.click(await screen.findByRole('button', { name: 'Measure again' }))

    expect(administrationApi.refreshStorage).toHaveBeenCalledOnce()
  })

  it('StorageCard_previews_what_the_recycle_purge_would_remove_before_removing_it', async () => {
    vi.mocked(administrationApi.recycle).mockResolvedValue({
      present: true,
      files: 2,
      bytes: 300,
      oldestAt: null,
      retentionDays: 0,
      preview: {
        olderThanDays: 30,
        files: 1,
        bytes: 100,
        oldestAt: null,
        truncated: false,
        names: [{ name: 'old/file.mkv', bytes: 100, recycledAt: '2026-01-01T00:00:00Z' }],
      },
    })
    vi.mocked(administrationApi.purgeRecycle).mockResolvedValue({ removed: 1, removedBytes: 100, failed: 0 })
    const user = userEvent.setup()
    renderWithProviders(<StorageCard />)

    await user.click(await screen.findByRole('button', { name: /Empty the recycle folder/ }))
    expect(await screen.findByText(/1 file, 100 B, would be removed/)).toBeInTheDocument()
    expect(administrationApi.purgeRecycle).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Remove these files' }))

    expect(administrationApi.purgeRecycle).toHaveBeenCalledWith(30)
    expect(await screen.findByText(/Removed 1 file/)).toBeInTheDocument()
  })
})
