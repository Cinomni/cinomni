import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { administrationApi } from '@/api/endpoints'
import type { StorageArea } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatBytes, formatDateTime, formatRelative } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { TextField } from '@/ui/TextField'

export const storageQueryKey = ['operations', 'storage'] as const
const recycleQueryKey = ['imports', 'recycle'] as const

const STATE_TONE: Record<string, Tone> = {
  Ample: 'success',
  Low: 'warning',
  Missing: 'danger',
  Unreadable: 'warning',
  Unknown: 'neutral',
}

const STATE_LABEL: Record<string, string> = {
  Ample: 'Enough room',
  Low: 'Low on space',
  Missing: 'Missing',
  Unreadable: 'Cannot be read',
  Unknown: 'Not measured yet',
}

/** What to do about an area, one line. Only said when the area needs something. */
function areaAdvice(area: StorageArea): string | null {
  switch (area.state) {
    case 'Low':
      return area.writesPaused
        ? 'Backups to this volume are refused until free space is back above the floor plus a margin. Free some space, or lower the floor in Settings.'
        : 'Free some space, or lower the floor in Settings.'
    case 'Missing':
      return 'The folder does not exist. Create it or fix the mount, then refresh.'
    case 'Unreadable':
      return 'Free space could not be read, so writes are not blocked. Check that the volume is mounted.'
    default:
      return null
  }
}

function UsageBar({ area }: { area: StorageArea }) {
  if (area.totalBytes === null || area.freeBytes === null || area.totalBytes <= 0) return null
  const usedPercent = Math.min(100, Math.max(0, Math.round(((area.totalBytes - area.freeBytes) / area.totalBytes) * 100)))
  return (
    <div
      role="meter"
      aria-label={`${area.label} volume used`}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={usedPercent}
      className="h-1.5 overflow-hidden rounded-full bg-elevated"
    >
      <div
        className={area.state === 'Low' ? 'h-full bg-warning' : 'h-full bg-accent'}
        style={{ width: `${usedPercent}%` }}
      />
    </div>
  )
}

function AreaRow({ area }: { area: StorageArea }) {
  const advice = areaAdvice(area)
  return (
    <li className="space-y-1.5 py-3">
      <div className="flex items-center justify-between gap-3">
        <span className="text-sm font-medium text-fg">{area.label}</span>
        <Badge tone={STATE_TONE[area.state] ?? 'neutral'}>{STATE_LABEL[area.state] ?? area.state}</Badge>
      </div>
      <UsageBar area={area} />
      <p className="text-meta text-muted">
        {area.freeBytes !== null && area.totalBytes !== null
          ? `${formatBytes(area.freeBytes)} free of ${formatBytes(area.totalBytes)}; floor ${formatBytes(area.floorBytes)}`
          : 'Free space not known'}
        {area.usage && (
          <>
            {' · '}Cinomni holds {formatBytes(area.usage.logicalBytes)}
            {area.usage.physicalBytes !== area.usage.logicalBytes && ` (${formatBytes(area.usage.physicalBytes)} on disk)`}
            {` in ${area.usage.files.toLocaleString()} files`}
          </>
        )}
        {area.simulated && ' · simulated for a drill'}
      </p>
      {advice && <p className="text-meta text-warning">{advice}</p>}
    </li>
  )
}

function RecycleModal({ open, onClose }: { open: boolean; onClose: () => void }) {
  const queryClient = useQueryClient()
  const [days, setDays] = useState('30')
  const parsed = Number(days)
  const valid = days.trim() !== '' && Number.isInteger(parsed) && parsed >= 0 && parsed <= 3650

  const preview = useQuery({
    queryKey: [...recycleQueryKey, valid ? parsed : null],
    queryFn: () => administrationApi.recycle(parsed),
    enabled: open && valid,
  })

  const purge = useMutation({
    mutationFn: () => administrationApi.purgeRecycle(parsed),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: recycleQueryKey })
      void queryClient.invalidateQueries({ queryKey: storageQueryKey })
      void administrationApi.refreshStorage()
    },
  })

  function close() {
    purge.reset()
    onClose()
  }

  const would = preview.data?.preview

  return (
    <Modal open={open} onClose={close} title="Empty the recycle folder">
      <div className="space-y-4">
        <p className="text-sm text-muted">
          Files replaced by an upgrade or an import are set aside in the recycle folder and kept until you remove them.
          This removes the ones set aside more than the number of days below ago. Nothing outside the recycle folder is
          touched.
        </p>
        <TextField
          label="Older than (days)"
          type="number"
          inputMode="numeric"
          min={0}
          max={3650}
          value={days}
          onChange={(event) => {
            purge.reset()
            setDays(event.target.value)
          }}
          hint="0 removes everything in the folder."
        />

        {!valid ? (
          <Alert tone="warning">Enter a whole number of days between 0 and 3650.</Alert>
        ) : preview.isPending ? (
          <LoadingBlock size="sm" label="Counting what would be removed" />
        ) : preview.isError ? (
          <Alert tone="danger">{errorMessage(preview.error)}</Alert>
        ) : would ? (
          <p className="text-sm text-fg" aria-live="polite">
            {would.files === 0
              ? 'Nothing is that old. No file would be removed.'
              : `${would.files.toLocaleString()} ${would.files === 1 ? 'file' : 'files'}, ${formatBytes(would.bytes)}, would be removed${would.truncated ? ' (the count is capped; there may be more)' : ''}.`}
          </p>
        ) : null}

        {would && would.names.length > 0 && (
          <ul className="max-h-40 overflow-auto rounded-control bg-elevated p-2 text-meta text-muted">
            {would.names.map((entry) => (
              <li key={entry.name} className="flex justify-between gap-3 py-0.5">
                <span className="min-w-0 break-all">{entry.name}</span>
                <span className="shrink-0">{formatBytes(entry.bytes)}</span>
              </li>
            ))}
          </ul>
        )}

        {purge.isError && <Alert tone="danger">{errorMessage(purge.error, 'The folder could not be emptied.')}</Alert>}
        {purge.isSuccess && (
          <Alert tone={purge.data.failed > 0 ? 'warning' : 'success'}>
            Removed {purge.data.removed.toLocaleString()} {purge.data.removed === 1 ? 'file' : 'files'} (
            {formatBytes(purge.data.removedBytes)}).
            {purge.data.failed > 0 && ` ${purge.data.failed} could not be removed; check the folder's permissions.`}
          </Alert>
        )}

        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={close}>
            Close
          </Button>
          <Button
            variant="danger"
            loading={purge.isPending}
            disabled={!valid || purge.isPending || !would || would.files === 0}
            onClick={() => purge.mutate()}
          >
            Remove these files
          </Button>
        </div>
      </div>
    </Modal>
  )
}

/**
 * Free space and size of every place the installation writes to. The server measures the volume each
 * folder really sits on, adds up what Cinomni itself holds on a slow cadence, and decides when writes
 * pause; this card shows it and offers the two actions an operator has: measure again, and empty the
 * recycle folder.
 */
export function StorageCard() {
  const queryClient = useQueryClient()
  const [recycleOpen, setRecycleOpen] = useState(false)

  const storage = useQuery({
    queryKey: storageQueryKey,
    queryFn: administrationApi.storage,
    refetchInterval: (query) => (query.state.data?.scan.running ? 3_000 : 20_000),
  })

  const refresh = useMutation({
    mutationFn: administrationApi.refreshStorage,
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: storageQueryKey }),
  })

  return (
    <Card as="section" className="space-y-3" aria-labelledby="storage-heading">
      <div className="flex items-center justify-between gap-3">
        <h2 id="storage-heading" className="font-medium text-fg">
          Storage
        </h2>
        <Button
          size="sm"
          variant="subtle"
          loading={refresh.isPending || storage.data?.scan.running}
          disabled={refresh.isPending || storage.data?.scan.running}
          onClick={() => refresh.mutate()}
        >
          Measure again
        </Button>
      </div>

      {storage.isPending ? (
        <LoadingBlock size="sm" label="Reading storage" />
      ) : storage.isError ? (
        <ErrorState
          title="Storage could not be read"
          message={errorMessage(storage.error)}
          onRetry={() => void storage.refetch()}
        />
      ) : (
        <>
          {storage.data.simulationActive && (
            <Alert tone="warning">
              Free space is being simulated for a drill. The numbers below are not the disk's.
            </Alert>
          )}
          {refresh.isError && <Alert tone="danger">{errorMessage(refresh.error)}</Alert>}

          <ul className="divide-y divide-line">
            {storage.data.areas.map((area) => (
              <AreaRow key={area.area} area={area} />
            ))}
          </ul>

          <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-2">
            <div>
              <dt className="text-faint">Cinomni holds</dt>
              <dd className="text-fg">
                {storage.data.totals
                  ? `${formatBytes(storage.data.totals.logicalBytes)} (${formatBytes(storage.data.totals.physicalBytes)} on disk)`
                  : 'Not measured yet'}
              </dd>
            </div>
            <div>
              <dt className="text-faint">Prepared copies</dt>
              <dd className="text-fg">
                {storage.data.preparedCopies.copies.toLocaleString()} {storage.data.preparedCopies.copies === 1 ? 'copy' : 'copies'},{' '}
                {formatBytes(storage.data.preparedCopies.bytes)}
              </dd>
            </div>
            <div>
              <dt className="text-faint">Recycle folder</dt>
              <dd className="text-fg">
                {storage.data.recycle.present
                  ? `${storage.data.recycle.files.toLocaleString()} ${storage.data.recycle.files === 1 ? 'file' : 'files'}, ${formatBytes(storage.data.recycle.logicalBytes)}`
                  : 'Empty or not created yet'}
              </dd>
            </div>
            <div>
              <dt className="text-faint">Last measured</dt>
              <dd className="text-fg">
                {storage.data.scan.running
                  ? 'Measuring now'
                  : storage.data.scan.lastCompletedAt
                    ? formatRelative(storage.data.scan.lastCompletedAt)
                    : 'Not yet'}
              </dd>
            </div>
          </dl>

          {storage.data.scan.complete === false && (
            <p className="text-xs text-faint">
              The last measurement stopped before it finished, so the sizes may be lower than the truth.
            </p>
          )}
          {storage.data.recycle.oldestAt && (
            <p className="text-xs text-faint">Oldest recycled file: {formatDateTime(storage.data.recycle.oldestAt)}.</p>
          )}

          <div className="flex flex-wrap items-center gap-3">
            <Button size="sm" variant="subtle" disabled={!storage.data.recycle.present} onClick={() => setRecycleOpen(true)}>
              Empty the recycle folder…
            </Button>
            <span className="text-xs text-faint">
              Free-space floor and automatic recycle retention are in Settings.
            </span>
          </div>
        </>
      )}

      <RecycleModal open={recycleOpen} onClose={() => setRecycleOpen(false)} />
    </Card>
  )
}
