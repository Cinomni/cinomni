import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { BackupNewest, BackupStatus } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { BackupCard } from './BackupCard'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { backup: vi.fn(), startBackup: vi.fn(), verifyBackup: vi.fn() },
}))

const NO_BACKUP: BackupNewest = {
  state: 'none',
  name: null,
  createdAt: null,
  sizeBytes: null,
  ageSeconds: null,
  checkedAt: null,
  reasonCode: null,
  nextAction: null,
}

function aNewest(overrides: Partial<BackupNewest>): BackupNewest {
  return {
    ...NO_BACKUP,
    name: '20260102T000000Z',
    createdAt: '2026-01-02T00:00:00Z',
    sizeBytes: 2048,
    ageSeconds: 3600,
    ...overrides,
  }
}

function aStatus(overrides: Partial<BackupStatus> = {}): BackupStatus {
  return {
    enabled: true,
    running: false,
    intervalSeconds: 86400,
    keepCount: 7,
    nextDueAt: null,
    newest: NO_BACKUP,
    lastVerified: null,
    restoration: 'unknown',
    lastSuccess: null,
    lastFailure: null,
    recentRuns: [],
    sets: [],
    setsAvailable: true,
    historyAvailable: true,
    ...overrides,
  }
}

beforeEach(() => {
  vi.clearAllMocks()
  vi.mocked(administrationApi.backup).mockResolvedValue(aStatus())
  vi.mocked(administrationApi.startBackup).mockResolvedValue({ started: true })
})

describe('BackupCard', () => {
  it('BackupCard_says_there_is_no_backup_yet_and_starts_one_on_request', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BackupCard />)

    expect(await screen.findByText(/There is no set yet\. Use Back up now/)).toBeInTheDocument()
    expect(screen.getByText('No backup yet')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Back up now' }))

    expect(administrationApi.startBackup).toHaveBeenCalledOnce()
    expect(administrationApi.startBackup).toHaveBeenCalledWith(false)
    expect(screen.queryByRole('button', { name: 'Use this folder' })).not.toBeInTheDocument()
  })

  it('BackupCard_accepts_an_unknown_folder_only_after_the_administrator_confirms_it', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        lastFailure: {
          at: new Date().toISOString(),
          reasonCode: 'backup.folder_not_recognized',
          nextAction: 'Mount the backup drive.',
          recoveredSince: false,
        },
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('The backup folder holds none of the backups made here.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Use this folder' }))
    await user.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(administrationApi.startBackup).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: 'Use this folder' }))
    await user.click(screen.getByRole('button', { name: 'Use it and back up' }))
    expect(administrationApi.startBackup).toHaveBeenCalledWith(true)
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

  it('BackupCard_does_not_call_a_backup_good_because_it_was_taken', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        newest: aNewest({ state: 'unchecked' }),
        lastSuccess: { stamp: '20260102T000000Z', at: '2026-01-02T00:00:00Z', sizeBytes: 2048, ageSeconds: 3600 },
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('Taken, not checked')).toBeInTheDocument()
    expect(screen.getByText('No set here has been checked and found good')).toBeInTheDocument()
    expect(screen.queryByText(/last good backup/i)).not.toBeInTheDocument()
    expect(screen.queryByText('Backed up')).not.toBeInTheDocument()
  })

  it('BackupCard_names_the_older_set_that_was_checked_without_lending_its_result_to_the_newest', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        newest: aNewest({ state: 'unchecked' }),
        lastVerified: { name: '20260101T000000Z', createdAt: '2026-01-01T00:00:00Z', checkedAt: '2026-01-01T01:00:00Z' },
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('Taken, not checked')).toBeInTheDocument()
    expect(screen.getByText(/20260101T000000Z/)).toBeInTheDocument()
    expect(screen.queryByText('Newest one checked')).not.toBeInTheDocument()
  })

  it.each([
    ['verified', 'Newest one checked'],
    ['check_failed', 'Newest one failed its check'],
    ['missing', 'Newest one is missing'],
    ['unknown', 'Cannot tell'],
  ] as const)('BackupCard_shows_the_state_the_server_gives_%s_whatever_the_sets_look_like', async (state, label) => {
    // The list would suggest the opposite: the card repeats the answer it was given and works none out.
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        newest: aNewest({ state }),
        sets: [
          {
            name: '20260102T000000Z',
            createdAt: '2026-01-02T00:00:00Z',
            sizeBytes: 2048,
            verification: { state: state === 'verified' ? 'failed' : 'verified', at: '2026-01-02T01:00:00Z', by: null, reasonCode: null },
          },
        ],
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText(label)).toBeInTheDocument()
  })

  it('BackupCard_says_what_to_do_about_a_newest_set_that_cannot_be_counted_on', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        newest: aNewest({
          state: 'missing',
          reasonCode: 'backup.set_missing',
          nextAction: 'Check that the drive is mounted.',
        }),
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText('The files of the newest backup are not in the backup folder.')).toBeInTheDocument()
    expect(screen.getByText('Check that the drive is mounted.')).toBeInTheDocument()
  })

  it('BackupCard_says_it_does_not_know_about_restores_and_about_a_folder_it_cannot_read', async () => {
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({ newest: { ...NO_BACKUP, state: 'unknown', reasonCode: 'backup.folder_unreadable', nextAction: 'x' }, setsAvailable: false }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findByText(/^Not known/)).toBeInTheDocument()
    expect(screen.getByText('The backup folder could not be read, so its sets cannot be listed.')).toBeInTheDocument()
    expect(screen.queryByText(/There is no set yet/)).not.toBeInTheDocument()
    expect(screen.queryByText('No set here has been checked and found good')).not.toBeInTheDocument()
  })

  it('BackupCard_marks_an_attempt_whose_set_is_no_longer_in_the_folder', async () => {
    const run = { completedAt: null, trigger: 'Scheduled', outcome: 'Succeeded', sizeBytes: 1, reasonCode: null }
    vi.mocked(administrationApi.backup).mockResolvedValue(
      aStatus({
        recentRuns: [
          { ...run, startedAt: '2026-01-02T00:00:00Z', stamp: '20260102T000000Z', setPresent: true },
          { ...run, startedAt: '2026-01-01T00:00:00Z', stamp: '20260101T000000Z', setPresent: false },
        ],
      }),
    )

    renderWithProviders(<BackupCard />)

    expect(await screen.findAllByText('Taken; its files are no longer in the folder')).toHaveLength(1)
  })
})
