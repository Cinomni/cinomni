import type {
  LibraryDuplicateKind,
  LibraryFile,
  LibraryFileState,
  LibraryScan,
  LibraryStateCounts,
} from '@/api/types'
import type { Tone } from '@/ui/Badge'
import { formatEpisodeCode } from '@/lib/format'

/** The states in the order an administrator works through them: what waits for them first. */
export const FILE_STATES: readonly LibraryFileState[] = [
  'NeedsReview',
  'Matched',
  'Adopting',
  'Registered',
  'Duplicate',
  'Missing',
  'Failed',
  'Ignored',
]

export const STATE_LABEL: Record<LibraryFileState, string> = {
  Matched: 'Ready to add',
  NeedsReview: 'Needs review',
  Adopting: 'Being added',
  Registered: 'In the library',
  Duplicate: 'Extra copy',
  Ignored: 'Left out',
  Missing: 'Missing',
  Failed: 'Unreadable',
}

export const STATE_TONE: Record<LibraryFileState, Tone> = {
  Matched: 'info',
  NeedsReview: 'warning',
  Adopting: 'accent',
  Registered: 'success',
  Duplicate: 'neutral',
  Ignored: 'neutral',
  Missing: 'danger',
  Failed: 'danger',
}

/** The key of a state in a folder's counts. */
export function countOf(counts: LibraryStateCounts, state: LibraryFileState): number {
  const key = (state.charAt(0).toLowerCase() + state.slice(1)) as keyof LibraryStateCounts
  return counts[key]
}

const REASON_TEXT: Record<string, string> = {
  no_title: 'The name has no title in it.',
  no_year: 'The name has no year, so more than one title could fit.',
  year_differs: 'The year in the name is not the year of the closest title.',
  title_differs: 'The closest title is not written like the name.',
  several_candidates: 'More than one title fits. Choose the right one.',
  no_candidate: 'No title was found for this name.',
  names_disagree: 'The file and its folder name two different titles or years.',
  conflicting_ids: 'The ids in the names point to different titles.',
  unknown_id: 'The id in the name is not one any provider knows.',
  split_file: 'It looks like one part of a film split over several files.',
  episode_unknown: 'The name does not say which episode this is.',
  episodes_overlap: 'Another file already covers some of these episodes.',
  structure_unavailable: 'The series has no episode list yet. Try again after its details have loaded.',
  catalog_refused: 'The catalogue refused the title.',
  adoption_failed: 'Adding the file failed. Try again.',
  waiting_for_episodes: 'Waiting for the series episode list to load.',
  trying_again: 'Trying again shortly.',
  no_provider: 'No metadata provider is configured, so only a film can be added, by its file name.',
  provider_unavailable: 'The metadata provider did not answer. The next scan tries again.',
  match_requested: 'Being identified again.',
  file_changed: 'The file changed while it was being read. The next scan reads it again.',
  extra_copy: 'The library already plays another copy.',
  replaced: 'Another copy was chosen instead.',
  left_out: 'Left out by an administrator.',
  work_removed: 'Its title was removed from the library.',
  kept_without_proof: 'Its title was removed. The file was left because nothing shows that Cinomni put it here.',
  file_gone: 'The file is no longer in the folder.',
  not_readable: 'Cinomni may not read this file.',
  not_a_video: 'This is not a video file.',
  probe_failed: 'The file could not be read as a video.',
  probe_timed_out: 'Reading the file took too long. The next scan tries again.',
  probe_unavailable: 'The tool that reads videos is not available right now.',
  path_too_long: 'The path of this file is too long.',
  unreadable_name: 'The name of this file cannot be read.',
}

/** What a file's reason says, in words. The server's own detail wins when it has one. */
export function reasonText(file: Pick<LibraryFile, 'reason' | 'detail'>): string | null {
  if (file.detail) return file.detail
  if (!file.reason) return null
  return REASON_TEXT[file.reason] ?? null
}

const DUPLICATE_TEXT: Record<LibraryDuplicateKind, string> = {
  SameContent: 'Same content as',
  OtherQuality: 'Other quality of',
  OtherEdition: 'Other edition of',
  OtherEpisodes: 'Shares some episodes with',
}

export function duplicateText(kind: LibraryDuplicateKind): string {
  return DUPLICATE_TEXT[kind]
}

/** `S01E02`, `S01E02–E03`, or an air date or absolute number for the files that are named that way. */
export function episodeCodeOf(file: Pick<LibraryFile, 'season' | 'episodes' | 'airDate' | 'absoluteNumbers'>): string | null {
  if (file.season != null && file.episodes.length > 0) {
    const first = file.episodes[0] ?? 0
    const last = file.episodes[file.episodes.length - 1] ?? first
    const code = formatEpisodeCode(file.season, first)
    return last === first ? code : `${code}–E${String(last).padStart(2, '0')}`
  }
  if (file.airDate) return file.airDate
  if (file.absoluteNumbers.length > 0) return `Episode ${file.absoluteNumbers.join(', ')}`
  return null
}

/** Whether a scan is still going: the page polls for as long as one is. */
export function isActiveScan(scan: Pick<LibraryScan, 'state'> | null | undefined): boolean {
  return scan?.state === 'Queued' || scan?.state === 'Running'
}

const SCAN_REASON_TEXT: Record<string, string> = {
  root_unavailable:
    'The folder could not be reached, or it is empty although it held files before. Nothing was changed. Check that the drive or share is mounted, then scan again.',
  missing_needs_confirmation:
    'Many files that were here are gone at once. Nothing was marked missing. Confirm only if you removed them on purpose.',
  too_many_files: 'The folder holds more files than Cinomni is set to scan.',
  interrupted_too_often: 'The scan was interrupted too many times and stopped.',
  scan_error: 'The scan stopped because of an error.',
  files_settling: 'Some files were still being written and were left for the next scan.',
}

export function scanReasonText(scan: Pick<LibraryScan, 'reason' | 'detail'>): string | null {
  if (scan.detail) return scan.detail
  return scan.reason ? (SCAN_REASON_TEXT[scan.reason] ?? null) : null
}

/** `1,2` and `1-3` and `1, 2-4` as a sorted list of distinct numbers, or null when it is not one. */
export function parseEpisodeList(text: string): number[] | null {
  const numbers = new Set<number>()
  for (const part of text.split(',')) {
    const piece = part.trim()
    if (!piece) continue
    const range = /^(\d{1,4})\s*-\s*(\d{1,4})$/.exec(piece)
    if (range) {
      const from = Number(range[1])
      const to = Number(range[2])
      if (to < from || to - from > 200) return null
      for (let n = from; n <= to; n += 1) numbers.add(n)
    } else if (/^\d{1,4}$/.test(piece)) {
      numbers.add(Number(piece))
    } else {
      return null
    }
  }
  return numbers.size > 0 ? [...numbers].sort((a, b) => a - b) : null
}
