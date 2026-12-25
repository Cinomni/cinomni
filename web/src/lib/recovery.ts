import type { Failure, FailureClass, GoalAction } from '@/api/types'
import type { Tone } from '@/ui/Badge'
import { formatDateTime } from '@/lib/format'

/** What each class of failure means to the person reading it: whose fault it is, and so what happens next. */
export const failureClassLabel: Record<FailureClass, string> = {
  Release: 'The release',
  Environment: 'This installation',
  Provider: 'An indexer',
  Manual: 'Stopped by a person',
}

export const failureClassTone: Record<FailureClass, Tone> = {
  Release: 'danger',
  Environment: 'warning',
  Provider: 'warning',
  Manual: 'neutral',
}

/** Said once under a failure, so the class is not a bare word: it tells what the system does about it. */
export const failureClassConsequence: Record<FailureClass, string> = {
  Release: 'The release is set aside and another one is looked for.',
  Environment: 'Nothing is set aside: the same release is tried again when the cause is gone.',
  Provider: 'Nothing is set aside: the search is tried again when the indexer answers.',
  Manual: 'Nothing is set aside. The goal looks again by itself later.',
}

/** What a goal does next without anybody, as a short phrase. */
export const goalActionLabel: Record<GoalAction, string> = {
  None: 'Nothing',
  Search: 'Search again',
  WaitForDownload: 'Wait for the download',
  WaitForImport: 'Wait for the import',
}

/**
 * Plain words for the stable failure codes the server sends. A code this client does not know falls
 * back to the reason sentence the server wrote, so an unknown code still reads as something.
 */
const CODE_TEXT: Readonly<Record<string, string>> = {
  'downloads.stalled': 'The download stopped moving',
  'downloads.metadata_timeout': 'The magnet link never resolved',
  'downloads.unusable_name': 'The release has no usable file name',
  'downloads.engine_error': 'The download engine reported an error',
  'downloads.storage_error': 'The download could not be written to disk',
  'downloads.lost': 'The download engine lost the transfer',
  'downloads.removed': 'The download was removed',
  'downloads.not_started': 'The download never started',
  'downloads.link_unusable': 'The indexer gave a link that cannot be downloaded',
  'downloads.indexer_unavailable': 'The indexer could not be reached to fetch the release',
  'downloads.engine_unavailable': 'The download engine is not available',
  'downloads.network_held': 'Paused until the tunnel is verified',
  'downloads.storage_low': 'Paused: the download disk is nearly full',
  'downloads.storage_unavailable': 'Paused: the download folder cannot be used',
  'import.library_unavailable': 'The library folder is not there',
  'import.library_conflict': 'The configured library is a folder Cinomni only reads',
  'import.library_not_recognised': 'The library folder is not the one Cinomni has been using',
  'import.staging_unavailable': 'The download folder is not there',
  'import.staged_files_gone': 'The downloaded files are gone',
  'import.storage_low': 'The library disk has no room',
  'import.probe_unavailable': 'The media probe is not available',
  'import.file_operation_failed': 'A file could not be moved into the library',
  'import.processing_failed': 'The import failed while it ran',
  'import.interrupted_too_often': 'The import was interrupted too often',
  'import.no_video_file': 'No video file was found',
  'import.outside_staging': 'The files are outside the download folder',
  'import.nothing_matched': 'No file could be matched to the title',
  'import.rejected': 'The files were rejected',
  'acquisition.download_vanished': 'The download disappeared from the engine',
  'acquisition.import_vanished': 'The import disappeared',
  'acquisition.cancelled_by_person': 'Called off by an administrator',
  'acquisition.satisfied_elsewhere': 'The title arrived another way',
  'playback.storage_low': 'The conversion disk has no room',
  'discovery.indexer.test_timed_out': 'It did not answer in time',
  'discovery.indexer.test_unreachable': 'It could not be reached',
  'discovery.indexer.test_unresolved': 'Its name does not resolve',
  'discovery.indexer.test_destination_refused': 'Its address is a private network, which is never contacted',
  'discovery.indexer.test_http_status': 'It answered with an error',
  'discovery.indexer.test_not_a_feed': 'It did not answer with a search feed',
  'discovery.indexer.test_bad_response': 'Its answer could not be read',
  'discovery.indexer.test_browser_challenge': 'It asked for a browser challenge',
  'discovery.indexer.test_failed': 'The search failed',
  'storage.missing': 'A folder is missing',
  'storage.below_floor': 'Below the free-space floor',
  'storage.in_library_folder': 'A folder of Cinomni is in a library folder it only reads',
}

/** The sentence for a failure: the known wording for its code, otherwise what the server said about it. */
export function failureText(failure: Pick<Failure, 'code' | 'reason'>): string {
  const known = failure.code ? CODE_TEXT[failure.code] : undefined
  return known ?? failure.reason
}

/** Wording for a bare code, such as an indexer's last failure; null when the code is not one of ours. */
export function codeText(code: string | null | undefined): string | null {
  return code ? (CODE_TEXT[code] ?? null) : null
}

/**
 * When something is due, relative to now: "in 5 min", "in 2 h", "any moment now" for a time that has
 * passed, since the job that acts on it runs on a timer and may be a minute late.
 */
export function formatDue(iso: string, now: number = Date.now()): string {
  const at = new Date(iso).getTime()
  if (Number.isNaN(at)) return iso
  const seconds = Math.round((at - now) / 1000)
  if (seconds <= 45) return 'any moment now'
  const minutes = Math.round(seconds / 60)
  if (minutes < 60) return `in ${minutes} min`
  const hours = Math.round(minutes / 60)
  if (hours < 24) return `in ${hours} h`
  const days = Math.round(hours / 24)
  if (days < 7) return `in ${days} d`
  return `on ${formatDateTime(iso)}`
}
