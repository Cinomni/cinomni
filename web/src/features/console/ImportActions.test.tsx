import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { catalogApi, importsApi } from '@/api/endpoints'
import type { ImportFileMatch, ImportJobDetail as ImportJobDetailWire, ImportJobSummary } from '@/api/types'
import { aSeason, anEpisode, aWork } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { ImportJobDetail } from './ImportJobDetail'

vi.mock('@/api/endpoints', () => ({
  importsApi: { get: vi.fn(), retry: vi.fn(), rematch: vi.fn(), discard: vi.fn() },
  catalogApi: { get: vi.fn(), seasons: vi.fn(), episodes: vi.fn() },
}))

function aJob(overrides: Partial<ImportJobSummary> = {}): ImportJobSummary {
  return {
    id: 'job-1',
    downloadTaskId: 'task-1',
    intentId: 'intent-1',
    state: 'Unmatched',
    sourcePath: '/downloads/pack',
    targetPath: null,
    assetId: null,
    reason: 'No file could be matched to the title.',
    fileCount: 2,
    reasonCode: 'import.nothing_matched',
    failureClass: 'Release',
    waitingSince: null,
    nextAttemptAt: null,
    deferrals: 0,
    attemptId: 'attempt-1',
    workId: 'work-1',
    createdAt: '2026-07-30T10:00:00Z',
    updatedAt: '2026-07-30T10:00:00Z',
    actions: ['Retry', 'Rematch', 'Discard'],
    ...overrides,
  }
}

function aFile(overrides: Partial<ImportFileMatch> = {}): ImportFileMatch {
  return {
    seq: 1,
    sourcePath: '/downloads/pack/odd-name.mkv',
    targetPath: null,
    assetId: '',
    unitIds: [],
    size: 1000,
    seasonNumber: null,
    episodeNumbers: [],
    state: 'Unresolved',
    reason: 'The name says nothing.',
    reasonCode: null,
    duplicateOfAssetId: null,
    ...overrides,
  }
}

function detail(job: ImportJobSummary, files: ImportFileMatch[] = [aFile()]): ImportJobDetailWire {
  return { job, files, mediaInfo: null, operations: [], history: [] }
}

const open = () => renderWithProviders(<ImportJobDetail jobId="job-1" open onClose={() => {}} />)

beforeEach(() => {
  vi.mocked(importsApi.get).mockResolvedValue(detail(aJob()))
  vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', title: 'Heat', kind: 'Series' }))
})

describe('ImportJobDetail decisions', () => {
  it('ImportJobDetail_says_nothing_happens_until_somebody_decides_and_offers_only_what_the_server_allows', async () => {
    vi.mocked(importsApi.get).mockResolvedValue(detail(aJob({ actions: ['Retry'] })))

    open()

    expect(await screen.findByText(/Nothing will happen until somebody decides/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry now' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Discard' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Say what the files are' })).not.toBeInTheDocument()
  })

  it('ImportJobDetail_shows_a_wait_with_its_cause_since_when_and_the_next_try_and_no_buttons', async () => {
    vi.mocked(importsApi.get).mockResolvedValue(
      detail(
        aJob({
          state: 'Pending',
          reason: 'The library folder is not there.',
          reasonCode: 'import.library_unavailable',
          failureClass: 'Environment',
          waitingSince: new Date(Date.now() - 600_000).toISOString(),
          nextAttemptAt: new Date(Date.now() + 4 * 60_000).toISOString(),
          deferrals: 3,
          actions: [],
        }),
      ),
    )

    open()

    expect(await screen.findByText('This installation')).toBeInTheDocument()
    expect(screen.getByText(/put off 3 times/)).toBeInTheDocument()
    expect(screen.getByText(/tries again in 4 min/)).toBeInTheDocument()
    expect(screen.getByText('import.library_unavailable')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Retry now' })).not.toBeInTheDocument()
  })

  it('ImportJobDetail_retries_with_one_click', async () => {
    const user = userEvent.setup()
    vi.mocked(importsApi.retry).mockResolvedValue(undefined)

    open()
    await user.click(await screen.findByRole('button', { name: 'Retry now' }))

    await waitFor(() => expect(importsApi.retry).toHaveBeenCalledWith('job-1'))
    expect(await screen.findByText(/Queued\. The import tries again now/)).toBeInTheDocument()
  })

  it('ImportJobDetail_discards_only_after_confirmation_and_says_what_happens_to_the_files', async () => {
    const user = userEvent.setup()
    vi.mocked(importsApi.discard).mockResolvedValue(undefined)

    open()
    await user.click(await screen.findByRole('button', { name: 'Discard' }))
    expect(importsApi.discard).not.toHaveBeenCalled()
    expect(screen.getByText(/files stay in the download folder/i)).toBeInTheDocument()
    await user.click(screen.getByRole('checkbox', { name: /delete the downloaded files/i }))
    expect(screen.getByText(/still seeding keeps them until it is done/i)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Discard import' }))

    await waitFor(() => expect(importsApi.discard).toHaveBeenCalledWith('job-1', true))
  })

  it('ImportJobDetail_matches_the_files_of_a_series_to_the_episodes_chosen', async () => {
    const user = userEvent.setup()
    vi.mocked(catalogApi.seasons).mockResolvedValue([aSeason({ id: 's1', number: 1 })])
    vi.mocked(catalogApi.episodes).mockResolvedValue([
      anEpisode({ id: 'e1', seasonNumber: 1, number: 1, title: 'Pilot' }),
      anEpisode({ id: 'e2', seasonNumber: 1, number: 2, title: 'Second' }),
    ])
    vi.mocked(importsApi.rematch).mockResolvedValue(undefined)

    open()
    await user.click(await screen.findByRole('button', { name: 'Say what the files are' }))
    expect(screen.getByRole('button', { name: 'Import as chosen' })).toBeDisabled()
    await user.selectOptions(await screen.findByLabelText('Season for file 1'), '1')
    await user.click(await screen.findByRole('checkbox', { name: /S01E02/ }))
    await user.click(screen.getByRole('button', { name: 'Import as chosen' }))

    await waitFor(() => expect(importsApi.rematch).toHaveBeenCalledWith('job-1', [{ seq: 1, unitIds: ['e2'] }]))
  })

  it('ImportJobDetail_matches_the_file_of_a_film_to_the_film_itself', async () => {
    const user = userEvent.setup()
    vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', title: 'Heat', kind: 'Movie' }))
    vi.mocked(importsApi.rematch).mockResolvedValue(undefined)

    open()
    await user.click(await screen.findByRole('button', { name: 'Say what the files are' }))
    await user.click(await screen.findByRole('checkbox', { name: /This is “Heat”/ }))
    await user.click(screen.getByRole('button', { name: 'Import as chosen' }))

    await waitFor(() => expect(importsApi.rematch).toHaveBeenCalledWith('job-1', [{ seq: 1, unitIds: ['work-1'] }]))
  })

  it('ImportJobDetail_says_a_file_was_already_in_the_library', async () => {
    vi.mocked(importsApi.get).mockResolvedValue(
      detail(aJob({ actions: [] }), [aFile({ state: 'AlreadyRegistered', duplicateOfAssetId: 'asset-1', reason: null })]),
    )

    open()

    expect(await screen.findByText(/The same content is in the library already/)).toBeInTheDocument()
  })
})
