import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { libraryFoldersApi, metadataApi } from '@/api/endpoints'
import type { LibraryFile, LibraryRoot, LibraryScan } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { LibraryFoldersPage } from './LibraryFoldersPage'

vi.mock('@/api/endpoints', () => ({
  libraryFoldersApi: {
    roots: vi.fn(),
    confirmLibrary: vi.fn(),
    suggestions: vi.fn(),
    addRoot: vi.fn(),
    updateRoot: vi.fn(),
    removeRoot: vi.fn(),
    scans: vi.fn(),
    skipped: vi.fn(),
    startScan: vi.fn(),
    cancelScan: vi.fn(),
    confirmMissing: vi.fn(),
    files: vi.fn(),
    adopt: vi.fn(),
    assign: vi.fn(),
    ignore: vi.fn(),
    restore: vi.fn(),
    matchAgain: vi.fn(),
    useCopy: vi.fn(),
  },
  metadataApi: { search: vi.fn() },
  catalogApi: { getByExternalId: vi.fn() },
}))

function aScan(overrides: Partial<LibraryScan> = {}): LibraryScan {
  return {
    id: 'scan-1', rootId: 'root-1', trigger: 'Manual', state: 'Completed', phase: 'Done', cancelRequested: false,
    expected: null, seen: 40, added: 40, changed: 0, moved: 0, unchanged: 0, matched: 30, needsReview: 6,
    duplicates: 2, skipped: 0, links: 0, missing: 0, failed: 0, adopted: 0, missingUnconfirmed: 0,
    reason: null, detail: null, createdAt: '2026-12-24T10:00:00Z', startedAt: '2026-12-24T10:00:00Z',
    finishedAt: '2026-12-24T10:01:00Z', ...overrides,
  }
}

function aRoot(overrides: Partial<LibraryRoot> = {}): LibraryRoot {
  return {
    id: 'root-1', name: 'Films', path: '/media/Films', kind: 'Adopted', enabled: true, autoAdopt: false,
    readOnly: true, removing: false, problem: null, createdAt: '2026-12-24T09:00:00Z', lastScan: aScan(),
    counts: { matched: 30, needsReview: 6, adopting: 0, registered: 0, duplicate: 2, ignored: 0, missing: 0, failed: 0 },
    ...overrides,
  }
}

function aFile(overrides: Partial<LibraryFile> = {}): LibraryFile {
  return {
    id: 'file-1', rootId: 'root-1', path: 'Heat (1995)/Heat (1995).mkv', size: 1_000_000, modifiedAt: '2026-12-01T00:00:00Z',
    state: 'Matched', reason: null, detail: null, origin: 'Adopted', kind: 'Movie', parsedTitle: 'Heat', parsedYear: 1995,
    season: null, episodes: [], absoluteNumbers: [], airDate: null, edition: null,
    match: { title: 'Heat', year: 1995, provider: 'tmdb', externalId: '949', workId: null, source: 'Provider', confidence: 'High', locked: false },
    candidates: [], duplicate: null, video: { width: 1920, height: 1080, codec: 'h264' }, durationSeconds: 100,
    assetId: null, firstSeenAt: '2026-12-24T10:00:00Z', missingSince: null, ...overrides,
  }
}

const filesPage = (items: LibraryFile[]) => ({ items, total: items.length, offset: 0, limit: 50 })

beforeEach(() => {
  vi.resetAllMocks()
  vi.mocked(libraryFoldersApi.roots).mockResolvedValue([aRoot()])
  vi.mocked(libraryFoldersApi.files).mockResolvedValue(filesPage([aFile()]))
  vi.mocked(libraryFoldersApi.scans).mockResolvedValue([aScan()])
  vi.mocked(libraryFoldersApi.suggestions).mockResolvedValue({
    adoptionBase: '/media',
    folders: [{ name: 'Series', path: '/media/Series', added: false, problem: null }],
  })
})

describe('LibraryFoldersPage', () => {
  it('says_why_nothing_is_written_to_the_library_whichever_folder_is_open', async () => {
    const message = 'The configured library is, holds or lies inside the library folder "Films".'
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([
      aRoot({ id: 'managed', name: 'Cinomni library', path: '/data/library', kind: 'Managed', readOnly: false,
        problem: { error: 'import.library_conflict', message, canConfirm: false } }),
      aRoot({ name: 'Films' }),
    ])
    renderWithProviders(<LibraryFoldersPage />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Nothing is written to the library')
    expect(alert).toHaveTextContent(message)
    expect(alert).toHaveTextContent('/data/library')
    expect(within(alert).queryByRole('button')).not.toBeInTheDocument()
  })

  it('takes_the_configured_folder_for_the_library_only_after_a_person_confirms_it', async () => {
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.confirmLibrary).mockResolvedValue([])
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([
      aRoot({ id: 'managed', name: 'Cinomni library', path: '/data/library', kind: 'Managed', readOnly: false,
        problem: { error: 'import.library_not_recognised', message: 'Its mark is not in it.', canConfirm: true } }),
    ])
    renderWithProviders(<LibraryFoldersPage />)

    await user.click(await screen.findByRole('button', { name: 'Use the configured folder as the library' }))
    expect(libraryFoldersApi.confirmLibrary).not.toHaveBeenCalled()
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Use this folder' }))

    expect(libraryFoldersApi.confirmLibrary).toHaveBeenCalledOnce()
  })

  it('shows_what_a_file_was_understood_as_next_to_its_relative_path', async () => {
    renderWithProviders(<LibraryFoldersPage />)

    expect(await screen.findByText('Heat (1995)/Heat (1995).mkv')).toBeInTheDocument()
    expect(screen.getByText('Sure')).toBeInTheDocument()
    expect(screen.getByText(/Cinomni only reads this folder/)).toBeInTheDocument()
  })

  it('says_which_folder_an_extra_copys_original_is_in_when_it_is_not_this_one', async () => {
    vi.mocked(libraryFoldersApi.files).mockResolvedValue(
      filesPage([
        aFile({
          state: 'Duplicate',
          duplicate: { kind: 'OtherQuality', ofFileId: 'file-9', ofPath: 'Show/S01E01.mkv', ofRootId: 'root-2', ofFolder: 'Shows' },
        }),
      ]),
    )
    renderWithProviders(<LibraryFoldersPage />)

    expect(await screen.findByText('Other quality of Show/S01E01.mkv in Shows')).toBeInTheDocument()
  })

  it('shows_state_and_actions_of_each_file_as_a_card_on_a_narrow_screen', async () => {
    const matches = vi.fn().mockImplementation((query: string) => ({
      matches: true, media: query, addEventListener: vi.fn(), removeEventListener: vi.fn(),
    }))
    vi.stubGlobal('matchMedia', matches)
    try {
      renderWithProviders(<LibraryFoldersPage />)

      const list = await screen.findByRole('list', { name: /Files of this folder/ })
      expect(within(list).getByText('Ready to add')).toBeInTheDocument()
      expect(within(list).getByRole('button', { name: 'Correct Heat (1995)/Heat (1995).mkv' })).toBeInTheDocument()
      expect(screen.queryByRole('table')).not.toBeInTheDocument()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('adds_ready_files_only_after_a_confirmation_that_says_nothing_on_the_disk_changes', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.adopt).mockResolvedValue({ accepted: 30, skipped: [] })
    renderWithProviders(<LibraryFoldersPage />)

    // Act — the button only opens the confirmation.
    await user.click(await screen.findByRole('button', { name: 'Add 30 ready files' }))
    const dialog = await screen.findByRole('dialog')

    // Assert
    expect(libraryFoldersApi.adopt).not.toHaveBeenCalled()
    expect(within(dialog).getByText(/No file is moved, renamed, written or deleted/)).toBeInTheDocument()
    expect(within(dialog).getByText(/Nothing is searched for or downloaded/)).toBeInTheDocument()

    await user.click(within(dialog).getByRole('button', { name: 'Add 30 files' }))
    expect(libraryFoldersApi.adopt).toHaveBeenCalledWith({ rootId: 'root-1' })
    expect(await screen.findByText('Adding 30 files.')).toBeInTheDocument()
  })

  it('shows_the_server_reason_next_to_the_path_field_when_a_folder_is_refused', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.addRoot).mockRejectedValue(
      new ApiError(400, 'import.library_path_system', 'That is a folder of the system, not of a library.'),
    )
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    await user.click(await screen.findByRole('button', { name: 'Add folder' }))
    const dialog = await screen.findByRole('dialog')
    await user.type(await within(dialog).findByLabelText('Path of the folder'), '/etc')
    await user.click(within(dialog).getByRole('button', { name: 'Add folder' }))

    // Assert
    expect(await screen.findByText('That is a folder of the system, not of a library.')).toBeInTheDocument()
  })

  it('offers_the_suggested_folders_and_fills_the_path_from_one', async () => {
    const user = userEvent.setup()
    renderWithProviders(<LibraryFoldersPage />)

    await user.click(await screen.findByRole('button', { name: 'Add folder' }))
    await user.click(await screen.findByRole('button', { name: /Series/ }))

    expect(screen.getByLabelText('Path of the folder')).toHaveValue('/media/Series')
  })

  it('asks_for_confirmation_of_a_mass_disappearance_before_marking_anything', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([
      aRoot({ lastScan: aScan({ reason: 'missing_needs_confirmation', missingUnconfirmed: 120 }) }),
    ])
    vi.mocked(libraryFoldersApi.confirmMissing).mockResolvedValue(aScan({ id: 'scan-2', state: 'Queued', phase: 'Waiting' }))
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    expect(await screen.findByText(/Nothing was marked missing/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Confirm 120 missing' }))

    // Assert
    expect(libraryFoldersApi.confirmMissing).toHaveBeenCalledWith('scan-1')
  })

  it('shows_progress_and_a_cancel_button_while_a_scan_runs', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([
      aRoot({ lastScan: aScan({ state: 'Running', phase: 'Reading', expected: 100, seen: 25, finishedAt: null }) }),
    ])
    vi.mocked(libraryFoldersApi.cancelScan).mockResolvedValue(undefined)
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    const bar = await screen.findByRole('progressbar', { name: 'Scan progress' })
    await user.click(screen.getByRole('button', { name: 'Cancel scan' }))

    // Assert
    expect(bar).toHaveAttribute('aria-valuenow', '25')
    expect(libraryFoldersApi.cancelScan).toHaveBeenCalledWith('scan-1')
  })

  it('names_what_the_last_scan_skipped_under_its_reason_and_says_when_there_is_more', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([aRoot({ lastScan: aScan({ skipped: 1201, links: 1 }) })])
    vi.mocked(libraryFoldersApi.skipped).mockResolvedValue({
      total: 1202, namesPerReason: 2, complete: true,
      reasons: [
        { reason: 'ExtraFile', total: 1, paths: ['Heat (1995)/Heat-trailer.mkv'] },
        { reason: 'Link', total: 1, paths: ['shortcut.mkv'] },
        { reason: 'NotVideo', total: 1200, paths: ['a.jpg', 'b.jpg'] },
      ],
    })
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    await user.click(await screen.findByText('Skipped'))

    // Assert
    expect(libraryFoldersApi.skipped).toHaveBeenCalledWith('scan-1')
    const extras = await screen.findByRole('region', { name: /Samples, trailers and other extras/ })
    expect(within(extras).getByText('Heat (1995)/Heat-trailer.mkv')).toBeInTheDocument()
    expect(within(extras).queryByText(/The first/)).not.toBeInTheDocument()
    const others = screen.getByRole('region', { name: /Not videos/ })
    expect(within(others).getByText('(1200)')).toBeInTheDocument()
    expect(within(others).getByText('The first 2 of 1200.')).toBeInTheDocument()
    expect(screen.queryByText(/Scan again to see them/)).not.toBeInTheDocument()
  })

  it('says_so_when_a_scan_ran_before_the_skipped_names_were_kept', async () => {
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([aRoot({ lastScan: aScan({ skipped: 12 }) })])
    vi.mocked(libraryFoldersApi.skipped).mockResolvedValue({ total: 12, namesPerReason: 50, complete: false, reasons: [] })

    renderWithProviders(<LibraryFoldersPage />)

    expect(await screen.findByText(/This scan skipped 12 entries/)).toHaveTextContent('Scan again to see them')
  })

  it('offers_no_list_when_the_scan_skipped_nothing', async () => {
    renderWithProviders(<LibraryFoldersPage />)

    expect(await screen.findByText('Last scan finished')).toBeInTheDocument()
    expect(screen.queryByText('Skipped')).not.toBeInTheDocument()
    expect(libraryFoldersApi.skipped).not.toHaveBeenCalled()
  })

  it('does_not_say_a_folder_holds_no_video_while_it_is_still_being_read', async () => {
    vi.mocked(libraryFoldersApi.roots).mockResolvedValue([
      aRoot({ lastScan: aScan({ state: 'Running', phase: 'Reading', expected: null, seen: 0, finishedAt: null }) }),
    ])
    vi.mocked(libraryFoldersApi.files).mockResolvedValue({ items: [], total: 0, offset: 0, limit: 50, counts: {} } as never)

    renderWithProviders(<LibraryFoldersPage />)

    expect(await screen.findByText(/The folder is being read/)).toBeInTheDocument()
    expect(screen.queryByText(/found no video files/)).not.toBeInTheDocument()
  })

  it('says_the_files_stay_on_the_disk_when_a_folder_is_removed', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.removeRoot).mockResolvedValue(undefined)
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    await user.click(await screen.findByRole('button', { name: 'Remove folder' }))
    const dialog = await screen.findByRole('dialog')

    // Assert
    expect(within(dialog).getByText(/No file or folder is deleted, moved or changed on the disk/)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Remove folder' }))
    expect(libraryFoldersApi.removeRoot).toHaveBeenCalledWith('root-1')
  })

  it('corrects_a_file_by_choosing_one_of_the_candidates_it_stored', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.files).mockResolvedValue(
      filesPage([
        aFile({
          state: 'NeedsReview', reason: 'several_candidates', match: null,
          candidates: [
            { kind: 'Movie', title: 'Heat', year: 1995, provider: 'tmdb', externalId: '949', workId: null, overview: null, posterUrl: null },
          ],
        }),
      ]),
    )
    vi.mocked(libraryFoldersApi.assign).mockResolvedValue({ accepted: 1, skipped: [] })
    vi.mocked(metadataApi.search).mockResolvedValue([])
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    await user.click(await screen.findByRole('button', { name: /^Correct / }))
    await user.click(await screen.findByRole('button', { name: 'Use Heat' }))

    // Assert
    expect(libraryFoldersApi.assign).toHaveBeenCalledWith({
      fileIds: ['file-1'], adopt: false, kind: 'Movie', provider: 'tmdb', externalId: '949',
    })
  })

  it('lists_the_files_an_action_left_alone_with_their_reason', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(libraryFoldersApi.adopt).mockResolvedValue({
      accepted: 0,
      skipped: [{ fileId: 'file-1', error: 'import.library_file_not_adoptable', message: 'This file is in the library already.' }],
    })
    renderWithProviders(<LibraryFoldersPage />)

    // Act
    await user.click(await screen.findByRole('checkbox', { name: /^Select Heat/ }))
    await user.click(screen.getByRole('button', { name: 'Add to library' }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Add 1 file' }))

    // Assert
    expect(await screen.findByText('This file is in the library already.')).toBeInTheDocument()
  })
})
