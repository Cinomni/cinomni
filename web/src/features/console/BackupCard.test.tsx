import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { BackupStatus } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { BackupCard } from './BackupCard'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { backup: vi.fn(), startBackup: vi.fn(), verifyBackup: vi.fn() },
}))

function aStatus(overrides: Partial<BackupStatus> = {}): BackupStatus {
  return {
    enabled: true,
    running: false,
    intervalSeconds: 86400,
    keepCount: 7,
    nextDueAt: null,
    lastSuccess: null,
    lastFailure: null,
    recentRuns: [],
    sets: [],
    ...overrides,
  }
}

beforeEach(() => {
  vi.mocked(administrationApi.backup).mockResolvedValue(aStatus())
  vi.mocked(administrationApi.startBackup).mockResolvedValue({ started: true })
})

describe('BackupCard', () => {
  it('BackupCard_says_there_is_no_backup_yet_and_starts_one_on_request', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('There is no set yet. Use Back up now, then check it so you know it can be restored.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Back up now' }))

    expect(administrationApi.startBackup).toHaveBeenCalledOnce()
  })

  it('BackupCard_shows_the_failure_reason_with_its_next_action_until_a_later_run_worked', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        lastFailure: {
          at: new Date().toISOString(),
          reasonCode: 'backup.storage_low',
          nextAction: 'Free some space on the backup volume.',
          recoveredSince: false,
        },
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('The backup volume is too full.')).toBeInTheDocument()
    expect(screen.getByText(/Free some space on the backup volume\./)).toBeInTheDocument()
  })

  it('BackupCard_does_not_alarm_about_a_failure_that_a_later_backup_recovered_from', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        lastFailure: { at: new Date().toISOString(), reasonCode: 'backup.storage_low', nextAction: 'x', recoveredSince: true },
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText(/and a later one worked/)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('BackupCard_explains_a_409_instead_of_a_generic_failure', async () => {
    vi.mocked(administrationApi.startBackup).mockRejectedValue(
      new ApiError(409, 'backup.in_progress', 'A backup is already running. Wait for it to finish.'),
    )
    const user = userEvent.setup()
    renderWithProviders(<BackupCard />)

    await user.click(await screen.findByRole('button', { name: 'Back up now' }))

    expect(await screen.findByText('A backup is already running. Wait for it to finish.')).toBeInTheDocument()
  })

  it('BackupCard_verifies_the_chosen_set_by_name', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        sets: [
          {
            name: 'cinomni-20260101-000000',
            createdAt: '2026-01-01T00:00:00Z',
            sizeBytes: 2048,
            verification: { state: 'never', at: null, by: null, reasonCode: null },
          },
        ],
      }),
    )
    vi.mocked(administrationApi.verifyBackup).mockResolvedValue({
      name: 'cinomni-20260101-000000',
      state: 'verified',
      at: '2026-01-02T00:00:00Z',
      reasonCode: null,
      nextAction: null,
    })
    const user = userEvent.setup()
    renderWithProviders(<BackupCard />)

    await user.click(await screen.findByRole('button', { name: 'Check this set' }))

    expect(administrationApi.verifyBackup).toHaveBeenCalledWith('cinomni-20260101-000000')
  })
})
