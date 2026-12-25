import { useMutation, useQuery } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryRoot, LibraryScan } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Disclosure } from '@/ui/Disclosure'
import { isActiveScan, scanReasonText } from './folderLabels'
import { FOLDER_KEYS, useInvalidateFolders, useStartScan } from './folderQueries'
import { SkippedList } from './SkippedList'

const SCAN_TONE: Record<LibraryScan['state'], Tone> = {
  Queued: 'info',
  Running: 'accent',
  Completed: 'success',
  Cancelled: 'neutral',
  Failed: 'danger',
}

const PHASE_TEXT: Record<LibraryScan['phase'], string> = {
  Waiting: 'Waiting for its turn',
  Reading: 'Reading the files',
  Reconciling: 'Checking for files that are gone',
  Done: 'Finishing',
}

function plural(count: number, one: string, many = `${one}s`): string {
  return `${count} ${count === 1 ? one : many}`
}

/** What a scan has found so far, as the short list a person reads rather than every counter. */
function ScanCounts({ scan }: { scan: LibraryScan }) {
  const parts = [
    plural(scan.seen, 'file') + ' seen',
    scan.added > 0 && `${scan.added} new`,
    scan.changed > 0 && `${scan.changed} changed`,
    scan.moved > 0 && `${scan.moved} moved`,
    scan.matched > 0 && `${scan.matched} identified`,
    scan.needsReview > 0 && `${scan.needsReview} to review`,
    scan.duplicates > 0 && plural(scan.duplicates, 'extra copy', 'extra copies'),
    scan.adopted > 0 && `${scan.adopted} added`,
    scan.missing > 0 && `${scan.missing} missing`,
    scan.failed > 0 && `${scan.failed} unreadable`,
    scan.skipped > 0 && `${scan.skipped} skipped`,
    scan.links > 0 && plural(scan.links, 'link'),
  ].filter(Boolean)
  return <p className="text-sm text-muted">{parts.join(' · ')}</p>
}

function ScanProgress({ scan }: { scan: LibraryScan }) {
  const percent =
    scan.expected && scan.expected > 0 ? Math.min(100, Math.round((scan.seen / scan.expected) * 100)) : null
  return (
    <div className="space-y-2">
      <div className="flex items-center justify-between gap-3 text-sm">
        <span className="text-fg">
          {scan.cancelRequested ? 'Stopping after the current batch' : PHASE_TEXT[scan.phase]}
        </span>
        {percent !== null && <span className="tabular-nums text-muted">{percent}%</span>}
      </div>
      <div
        role="progressbar"
        aria-label="Scan progress"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={percent ?? undefined}
        className="h-1.5 overflow-hidden rounded-full bg-elevated"
      >
        <div
          className={percent === null ? 'h-full w-1/3 animate-pulse rounded-full bg-accent' : 'h-full rounded-full bg-accent transition-[width]'}
          style={percent === null ? undefined : { width: `${percent}%` }}
        />
      </div>
      <ScanCounts scan={scan} />
    </div>
  )
}

/**
 * The state of the folder's scans: progress with a way to stop one, what the last one concluded
 * (including the two cases that need a person: a folder that cannot be reached, and a mass disappearance
 * that asks for confirmation), and the history.
 */
export function ScanPanel({ root }: { root: LibraryRoot }) {
  const invalidate = useInvalidateFolders()
  const start = useStartScan()
  const scan = root.lastScan
  const active = isActiveScan(scan)

  const cancel = useMutation({
    mutationFn: (scanId: string) => libraryFoldersApi.cancelScan(scanId),
    onSuccess: () => invalidate(),
  })
  const confirm = useMutation({
    mutationFn: (scanId: string) => libraryFoldersApi.confirmMissing(scanId),
    onSuccess: () => invalidate(),
  })

  const reason = scan && !active ? scanReasonText(scan) : null
  const needsConfirmation = scan?.state === 'Completed' && scan.reason === 'missing_needs_confirmation'

  return (
    <section aria-labelledby="scan-heading" className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h3 id="scan-heading" className="text-section text-fg">
          Scan
        </h3>
        <div className="flex gap-2">
          {active && scan ? (
            <Button
              size="sm"
              variant="subtle"
              loading={cancel.isPending}
              disabled={scan.cancelRequested}
              onClick={() => cancel.mutate(scan.id)}
            >
              Cancel scan
            </Button>
          ) : (
            <Button
              size="sm"
              loading={start.isPending}
              disabled={!root.enabled || root.removing}
              onClick={() => start.mutate(root.id)}
            >
              {scan ? 'Scan again' : 'Scan now'}
            </Button>
          )}
        </div>
      </div>

      {(start.isError || cancel.isError || confirm.isError) && (
        <Alert tone="danger">{errorMessage(start.error ?? cancel.error ?? confirm.error)}</Alert>
      )}

      {!scan ? (
        <p className="text-sm text-muted">
          This folder has not been scanned yet. A scan reads the files and proposes what each one is. It adds
          nothing to the library until you say so.
        </p>
      ) : active ? (
        <ScanProgress scan={scan} />
      ) : (
        <div className="space-y-2">
          <p className="flex flex-wrap items-center gap-2 text-sm text-muted">
            <Badge tone={SCAN_TONE[scan.state]}>{scan.state === 'Completed' ? 'Last scan finished' : `Last scan ${scan.state.toLowerCase()}`}</Badge>
            {scan.finishedAt && <span>{formatDateTime(scan.finishedAt)}</span>}
          </p>
          <ScanCounts scan={scan} />
        </div>
      )}

      {reason && (
        <Alert tone={scan?.state === 'Failed' ? 'danger' : needsConfirmation ? 'warning' : 'info'}>{reason}</Alert>
      )}

      {needsConfirmation && scan && (
        <div className="space-y-2 rounded-control bg-surface p-3">
          <p className="text-sm text-fg">
            {plural(scan.missingUnconfirmed, 'file')} {scan.missingUnconfirmed === 1 ? 'was' : 'were'} not found. Check that the drive or share is mounted
            before confirming. Confirming scans the folder again and marks what is still not there as
            missing. Files on the disk are never touched.
          </p>
          <Button size="sm" variant="danger" loading={confirm.isPending} onClick={() => confirm.mutate(scan.id)}>
            Confirm {scan.missingUnconfirmed} missing
          </Button>
        </div>
      )}

      {scan && !active && <SkippedList scan={scan} />}
      <ScanHistory rootId={root.id} />
    </section>
  )
}

function ScanHistory({ rootId }: { rootId: string }) {
  const history = useQuery({
    queryKey: FOLDER_KEYS.scans(rootId),
    queryFn: () => libraryFoldersApi.scans(rootId),
  })

  return (
    <Disclosure title="History" hint="Earlier scans of this folder" className="border-t-0">
      {history.isPending ? (
        <p className="text-sm text-muted">Loading the history.</p>
      ) : history.isError ? (
        <p className="text-sm text-danger">{errorMessage(history.error)}</p>
      ) : history.data.length === 0 ? (
        <p className="text-sm text-muted">No scan has run yet.</p>
      ) : (
        <ul className="space-y-2">
          {history.data.map((scan) => (
            <li key={scan.id} className="space-y-0.5 rounded-control bg-surface px-3 py-2">
              <p className="flex flex-wrap items-center gap-2 text-sm text-fg">
                <Badge tone={SCAN_TONE[scan.state]}>{scan.state}</Badge>
                <span>{formatDateTime(scan.startedAt ?? scan.createdAt)}</span>
                <span className="text-faint">{scan.trigger === 'Scheduled' ? 'Scheduled' : 'Started by hand'}</span>
              </p>
              <ScanCounts scan={scan} />
              {scanReasonText(scan) && <p className="text-xs text-faint">{scanReasonText(scan)}</p>}
            </li>
          ))}
        </ul>
      )}
    </Disclosure>
  )
}
