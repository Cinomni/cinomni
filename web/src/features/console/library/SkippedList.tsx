import { useQuery } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryScan, LibrarySkipReason } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Disclosure } from '@/ui/Disclosure'
import { FOLDER_KEYS } from './folderQueries'

const SKIP_TEXT: Record<LibrarySkipReason, string> = {
  TooSmall: 'Too small to be a film or an episode',
  Settling: 'Still being written, or just arrived. The next scan looks at them',
  ExtraFile: 'Samples, trailers and other extras, by their name',
  ExtraFolder: 'Folders of extras, samples or subtitles',
  OtherName: 'Second names of files that are already counted',
  Link: 'Links, which are never followed',
  TooDeep: 'Folders deeper than a scan goes',
  ReservedFolder: 'Folders Cinomni keeps for itself',
  SystemFolder: 'Folders the system keeps for itself',
  Hidden: 'Hidden files and folders',
  PartialDownload: 'Downloads that are not finished',
  NotVideo: 'Not videos: subtitles, pictures, notes and the like',
  SpecialFile: 'Neither files nor folders',
}

/**
 * The entries the folder's last scan skipped, under the reason for each. The totals are the server's and
 * exact; the names are the first of each reason, relative to the folder, and it says when there are more.
 */
export function SkippedList({ scan }: { scan: LibraryScan }) {
  const count = scan.skipped + scan.links
  const skipped = useQuery({
    queryKey: FOLDER_KEYS.skipped(scan.id),
    queryFn: () => libraryFoldersApi.skipped(scan.id),
    enabled: count > 0,
  })
  if (count === 0) return null

  return (
    <Disclosure title="Skipped" hint="What the last scan did not look at, and why" className="border-t-0">
      {skipped.isPending ? (
        <p className="text-sm text-muted">Loading what was skipped.</p>
      ) : skipped.isError ? (
        <p className="text-sm text-danger">{errorMessage(skipped.error)}</p>
      ) : (
        <div className="space-y-4">
          {!skipped.data.complete && (
            <p className="text-sm text-muted">
              This scan skipped {skipped.data.total} entries, and not all of them were noted down because it ran on an
              earlier version. Scan again to see them.
            </p>
          )}
          {skipped.data.reasons.map((group) => (
            <section key={group.reason} aria-label={SKIP_TEXT[group.reason]} className="space-y-1">
              <h4 className="text-sm text-fg">
                {SKIP_TEXT[group.reason]} <span className="tabular-nums text-faint">({group.total})</span>
              </h4>
              <ul className="space-y-0.5 text-xs text-muted">
                {group.paths.map((path) => (
                  <li key={path} className="break-all font-mono">
                    {path}
                  </li>
                ))}
              </ul>
              {group.total > group.paths.length && (
                <p className="text-xs text-faint">
                  The first {group.paths.length} of {group.total}.
                </p>
              )}
            </section>
          ))}
        </div>
      )}
    </Disclosure>
  )
}
