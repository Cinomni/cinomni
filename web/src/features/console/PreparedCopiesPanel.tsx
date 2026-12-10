import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { PreparedCopy, PreparedCopyReport, PreparedCopyState } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatBytes, formatDateTime } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'

const PREPARED_QUERY_KEY = ['playback', 'prepared-copies']

/** How often the list is read again while a copy is queued or being made, so its progress moves. */
const REFRESH_MS = 30_000

const STATE_LABEL: Readonly<Record<PreparedCopyState, string>> = {
  Queued: 'Queued',
  Preparing: 'Preparing',
  Ready: 'Ready',
  Failed: 'Failed',
}

const STATE_TONE: Readonly<Record<PreparedCopyState, 'info' | 'accent' | 'success' | 'danger'>> = {
  Queued: 'info',
  Preparing: 'accent',
  Ready: 'success',
  Failed: 'danger',
}

/** "1 h 20 min", "25 min", "under a minute": how long a wait still is, for an operator. */
function formatWait(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 60) return 'under a minute'
  const minutes = Math.ceil(seconds / 60)
  const hours = Math.floor(minutes / 60)
  const rest = minutes % 60
  if (hours === 0) return `${minutes} min`
  return rest === 0 ? `${hours} h` : `${hours} h ${rest} min`
}

/**
 * The copies prepared for files this server cannot convert as fast as they play: what is queued, what is
 * being made and how far along, what is ready and how much disk it takes, and why any failed. A copy that
 * is not being made right now can be removed; the file then converts live again until a new one is ready.
 */
export function PreparedCopiesPanel() {
  const queryClient = useQueryClient()
  const { data, isPending, isError, error, refetch } = useQuery({
    queryKey: PREPARED_QUERY_KEY,
    queryFn: ({ signal }) => playbackApi.preparedCopies(signal),
    refetchInterval: (query) =>
      query.state.data?.copies.some((copy) => copy.state === 'Queued' || copy.state === 'Preparing') ? REFRESH_MS : false,
  })
  const remove = useMutation({
    mutationFn: (id: string) => playbackApi.removePreparedCopy(id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: PREPARED_QUERY_KEY }),
  })

  return (
    <div className="space-y-3 rounded-panel border border-line-soft bg-elevated/40 p-4">
      <div>
        <p className="text-body font-medium text-fg">Prepared copies</p>
        <p className="text-meta text-muted">
          Files this server cannot convert as fast as they play are converted ahead of time into a copy that plays
          everywhere.
        </p>
      </div>

      {remove.isError && <Alert tone="danger">{errorMessage(remove.error, 'The copy could not be removed.')}</Alert>}

      {isPending ? (
        <LoadingBlock label="Loading prepared copies" />
      ) : isError ? (
        <ErrorState message={errorMessage(error, 'Could not load the prepared copies.')} onRetry={() => void refetch()} />
      ) : (
        <CopyList report={data} removing={remove.isPending ? remove.variables : undefined} onRemove={(id) => remove.mutate(id)} />
      )}
    </div>
  )
}

interface CopyListProps {
  report: PreparedCopyReport
  removing: string | undefined
  onRemove: (id: string) => void
}

function CopyList({ report, removing, onRemove }: CopyListProps) {
  return (
    <div className="space-y-3 text-meta">
      <p className="text-muted">
        {formatBytes(report.usedBytes)} of {formatBytes(report.spaceBytes)} used
        {!report.enabled && ' · turned off: nothing new is prepared, and ready copies still play'}
      </p>
      {report.copies.length === 0 ? (
        <p className="text-muted">No copy has been needed yet.</p>
      ) : (
        <ul className="space-y-2">
          {report.copies.map((copy) => (
            <CopyRow key={copy.id} copy={copy} removing={removing === copy.id} onRemove={onRemove} />
          ))}
        </ul>
      )}
    </div>
  )
}

interface CopyRowProps {
  copy: PreparedCopy
  removing: boolean
  onRemove: (id: string) => void
}

function CopyRow({ copy, removing, onRemove }: CopyRowProps) {
  const name = copy.title ?? 'A file no longer in the library'
  const percent = copy.durationSeconds > 0 ? Math.floor((copy.preparedSeconds / copy.durationSeconds) * 100) : 0

  return (
    <li className="flex flex-wrap items-start justify-between gap-2 border-t border-line-soft pt-2 first:border-t-0 first:pt-0">
      <div className="min-w-0 space-y-0.5">
        <p className="flex flex-wrap items-center gap-2">
          <Badge tone={STATE_TONE[copy.state]}>{STATE_LABEL[copy.state]}</Badge>
          <span className="truncate text-fg">{name}</span>
        </p>
        <p className="text-muted">{details(copy, percent)}</p>
        {copy.failure && <p className="text-danger">{copy.failure}</p>}
      </div>
      {copy.state !== 'Preparing' && (
        <Button size="sm" variant="subtle" loading={removing} onClick={() => onRemove(copy.id)} aria-label={`Remove the copy of ${name}`}>
          Remove
        </Button>
      )}
    </li>
  )
}

function details(copy: PreparedCopy, percent: number): string {
  switch (copy.state) {
    case 'Ready':
      return [
        copy.sizeBytes !== null ? formatBytes(copy.sizeBytes) : null,
        copy.completedAt ? `ready since ${formatDateTime(copy.completedAt)}` : null,
        copy.lastPlayedAt ? `last played ${formatDateTime(copy.lastPlayedAt)}` : 'not played yet',
      ]
        .filter(Boolean)
        .join(' · ')
    case 'Failed':
      return `asked for ${formatDateTime(copy.requestedAt)}`
    default:
      return [
        `${percent}% converted`,
        copy.speed !== null ? `${copy.speed.toFixed(2)}× real time` : null,
        copy.remainingSeconds !== null ? `ready in about ${formatWait(copy.remainingSeconds)}` : null,
      ]
        .filter(Boolean)
        .join(' · ')
  }
}
