import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { administrationApi } from '@/api/endpoints'
import type { BackupRun, BackupSet, BackupState, BackupStatus } from '@/api/types'
import { ApiError, errorMessage } from '@/lib/api'
import { formatBytes, formatDateTime, formatRelative } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { Fold } from './Fold'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { backupReasonText } from './adminText'
import { setupQueryKey } from './SetupChecklistCard'

export const backupQueryKey = ['operations', 'backup'] as const

const STATE_TONE: Record<BackupState, Tone> = {
  none: 'warning',
  unchecked: 'info',
  verified: 'success',
  check_failed: 'danger',
  missing: 'danger',
  unknown: 'neutral',
}
const STATE_LABEL: Record<BackupState, string> = {
  none: 'No backup yet',
  unchecked: 'Taken, not checked',
  verified: 'Newest one checked',
  check_failed: 'Newest one failed its check',
  missing: 'Newest one is missing',
  unknown: 'Cannot tell',
}

const RESTORATION_TEXT: Record<BackupStatus['restoration'], string> = {
  unknown: 'Not known: a restore runs with the application stopped and leaves no record here',
}

const VERIFICATION_TONE: Record<string, Tone> = { verified: 'success', failed: 'danger', never: 'neutral' }
const VERIFICATION_LABEL: Record<string, string> = {
  verified: 'Checked and good',
  failed: 'Check failed',
  never: 'Not checked',
  unknown: 'Cannot tell',
}

function interval(seconds: number): string {
  if (seconds >= 86_400 && seconds % 86_400 === 0) {
    const days = seconds / 86_400
    return days === 1 ? 'every day' : `every ${days} days`
  }
  if (seconds >= 3600) return `every ${Math.round(seconds / 3600)} h`
  return `every ${Math.max(1, Math.round(seconds / 60))} min`
}

function SetRow({
  set,
  busy,
  onVerify,
  result,
}: {
  set: BackupSet
  busy: boolean
  onVerify: () => void
  result: string | null
}) {
  const state = set.verification.state
  return (
    <li className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 py-2.5">
      <div className="min-w-0 space-y-0.5">
        <p className="break-all font-mono text-sm text-fg">{set.name}</p>
        <p className="text-meta text-muted">
          {formatDateTime(set.createdAt)} · {formatBytes(set.sizeBytes)}
          {set.verification.at && ` · checked ${formatRelative(set.verification.at)}`}
        </p>
        {result && <p className="text-meta text-warning">{result}</p>}
      </div>
      <div className="flex shrink-0 items-center gap-2">
        <Badge tone={VERIFICATION_TONE[state] ?? 'neutral'}>{VERIFICATION_LABEL[state] ?? state}</Badge>
        <Button size="sm" variant="ghost" disabled={busy} onClick={onVerify}>
          Check this set
        </Button>
      </div>
    </li>
  )
}

function newestText({ newest }: BackupStatus): string {
  if (!newest.createdAt) return newest.state === 'unknown' ? 'Could not be read' : 'None'
  return [
    `taken ${formatRelative(newest.createdAt)}`,
    newest.sizeBytes ? formatBytes(newest.sizeBytes) : null,
    newest.checkedAt ? `last checked ${formatRelative(newest.checkedAt)}` : null,
  ]
    .filter(Boolean)
    .join(', ')
}

function lastVerifiedText(status: BackupStatus): string {
  if (status.lastVerified) return `${status.lastVerified.name}, checked ${formatRelative(status.lastVerified.checkedAt)}`
  if (!status.setsAvailable || !status.historyAvailable) return 'Could not be read'
  return 'No set here has been checked and found good'
}

function runText(run: BackupRun): string {
  if (run.outcome !== 'Succeeded') return run.reasonCode ? backupReasonText(run.reasonCode) : run.outcome
  return run.setPresent === false ? 'Taken; its files are no longer in the folder' : 'Taken'
}

/** Asked before a backup is written to a folder that holds none of the recorded ones: it may be an unmounted drive. */
function AcceptFolderModal({ open, onClose, onAccept }: { open: boolean; onClose: () => void; onAccept: () => void }) {
  return (
    <Modal open={open} onClose={onClose} title="Use this backup folder?">
      <div className="space-y-4">
        <p className="text-sm text-muted">
          The folder is missing or holds none of the backups made here. If its drive is not mounted, the backup would be
          written to the disk below it. Continue only if the folder is new or was emptied on purpose.
        </p>
        <div className="flex flex-wrap justify-end gap-2">
          <Button variant="ghost" onClick={onClose}>
            Cancel
          </Button>
          <Button onClick={onAccept}>Use it and back up</Button>
        </div>
      </div>
    </Modal>
  )
}

function Body({ status }: { status: BackupStatus }) {
  const queryClient = useQueryClient()
  const [confirming, setConfirming] = useState(false)

  const start = useMutation({
    mutationFn: (acceptFolder: boolean) => administrationApi.startBackup(acceptFolder),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: backupQueryKey })
      void queryClient.invalidateQueries({ queryKey: setupQueryKey })
    },
  })

  const verify = useMutation({
    mutationFn: (name: string) => administrationApi.verifyBackup(name),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: backupQueryKey })
      void queryClient.invalidateQueries({ queryKey: setupQueryKey })
    },
  })

  const running = status.running || start.isPending
  const failure = status.lastFailure
  const showFailure = failure !== null && !failure.recoveredSince
  const lastResult = verify.data && verify.data.state !== 'verified' ? verify.data : null

  return (
    <>
      {status.running && (
        <Alert tone="info">A backup is running now. This card updates when it finishes.</Alert>
      )}
      {showFailure && (
        <Alert tone="danger" title={backupReasonText(failure.reasonCode)}>
          {failure.nextAction} <span className="text-faint">(last attempt {formatRelative(failure.at)})</span>
        </Alert>
      )}
      {status.newest.nextAction && (
        <Alert tone={status.newest.state === 'unknown' ? 'warning' : 'danger'} title={backupReasonText(status.newest.reasonCode)}>
          {status.newest.nextAction}
        </Alert>
      )}
      {failure?.recoveredSince && (
        <p className="text-meta text-faint">
          An earlier attempt failed ({backupReasonText(failure.reasonCode).toLowerCase()}) {formatRelative(failure.at)} and a
          later one worked.
        </p>
      )}
      {start.isError && (
        <Alert tone={start.error instanceof ApiError && start.error.status === 409 ? 'info' : 'danger'}>
          {errorMessage(start.error, 'The backup could not be started.')}
        </Alert>
      )}
      {verify.isError && <Alert tone="danger">{errorMessage(verify.error, 'The set could not be checked.')}</Alert>}

      <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-2">
        <div>
          <dt className="text-faint">Newest backup</dt>
          <dd className="text-fg">{newestText(status)}</dd>
        </div>
        <div>
          <dt className="text-faint">Last one checked and good</dt>
          <dd className="break-words text-fg">{lastVerifiedText(status)}</dd>
        </div>
        <div>
          <dt className="text-faint">Last restore</dt>
          <dd className="text-fg">{RESTORATION_TEXT[status.restoration]}</dd>
        </div>
        <div>
          <dt className="text-faint">Next one</dt>
          <dd className="text-fg">
            {!status.enabled ? 'Schedule is off' : status.nextDueAt ? formatDateTime(status.nextDueAt) : 'When the application next checks'}
          </dd>
        </div>
        <div>
          <dt className="text-faint">Schedule</dt>
          <dd className="text-fg">{status.enabled ? interval(status.intervalSeconds) : 'Off; manual backups still work'}</dd>
        </div>
        <div>
          <dt className="text-faint">Kept</dt>
          <dd className="text-fg">
            The newest {status.keepCount} (change in{' '}
            <Link to="/console/settings" className="text-accent underline-offset-4 hover:underline">
              Settings
            </Link>
            )
          </dd>
        </div>
      </dl>

      <div className="flex flex-wrap items-center gap-3">
        <Button loading={running} disabled={running} onClick={() => start.mutate(false)}>
          Back up now
        </Button>
        {showFailure && failure.reasonCode === 'backup.folder_not_recognized' && (
          <Button variant="subtle" disabled={running} onClick={() => setConfirming(true)}>
            Use this folder
          </Button>
        )}
        {start.isSuccess && !status.running && (
          <span className="text-meta text-faint" role="status">
            Started. It usually takes a few seconds.
          </span>
        )}
      </div>

      <AcceptFolderModal
        open={confirming}
        onClose={() => setConfirming(false)}
        onAccept={() => {
          setConfirming(false)
          start.mutate(true)
        }}
      />

      <div>
        <h3 className="text-sm font-medium text-fg">Backup sets</h3>
        {!status.setsAvailable ? (
          <p className="py-2 text-meta text-muted">The backup folder could not be read, so its sets cannot be listed.</p>
        ) : status.sets.length === 0 ? (
          <p className="py-2 text-meta text-muted">
            There is no set yet. Use Back up now, then check it: a check reads the whole set again and compares it with
            its manifest.
          </p>
        ) : (
          <ul className="divide-y divide-line">
            {status.sets.map((set) => (
              <SetRow
                key={set.name}
                set={set}
                busy={verify.isPending}
                onVerify={() => verify.mutate(set.name)}
                result={
                  lastResult && lastResult.name === set.name
                    ? `${backupReasonText(lastResult.reasonCode)}${lastResult.nextAction ? ` ${lastResult.nextAction}` : ''}`
                    : null
                }
              />
            ))}
          </ul>
        )}
      </div>

      {status.recentRuns.length > 0 && (
        <Fold title="Recent attempts">
          <ul className="divide-y divide-line text-sm">
            {status.recentRuns.map((run) => (
              <li key={`${run.startedAt}-${run.trigger}`} className="flex flex-wrap justify-between gap-2 py-1.5">
                <span className="text-fg">
                  {formatDateTime(run.startedAt)} <span className="text-faint">· {run.trigger}</span>
                </span>
                <span className={run.outcome === 'Succeeded' ? 'text-fg' : 'text-muted'}>{runText(run)}</span>
              </li>
            ))}
          </ul>
        </Fold>
      )}

      <Fold title="What is not covered, and how to restore">
        <div className="space-y-2 text-sm text-muted">
          <p>
            A backup is a copy of the database only: accounts, the library index, progress, requests and decisions. It is
            not your media files, your <span className="font-mono">.env</span> (which holds the secret key stored
            credentials need), or the download and transcode folders.
          </p>
          <p>
            A backup is a credential store and cannot be downloaded here on purpose. Copy the backup folder off this
            machine with the tools you already use; a backup on the disk that fails is not one.
          </p>
          <p>
            A check proves that a set is complete and unchanged since it was taken. Only restoring it proves that it can
            be restored: the guide below describes a practice run into a scratch database.
          </p>
          <p>
            Restoring replaces the whole database and is done from the command line with the application stopped. The
            steps are in <span className="font-mono">docs/administration/backup-and-restore.md</span> and in
            DEPLOYMENT.md, under Restoring.
          </p>
        </div>
      </Fold>
    </>
  )
}

/**
 * Backups: what is known about the newest one, which one was last checked and found good, what went wrong
 * and what to do about it, a manual backup and the check of a set. The server decides everything — whether a
 * run may start, why it failed, whether a set is good, what the newest one's state is — and this card shows
 * it. It never offers a download or a path.
 */
export function BackupCard() {
  const backup = useQuery({
    queryKey: backupQueryKey,
    queryFn: administrationApi.backup,
    refetchInterval: (query) => (query.state.data?.running ? 2_000 : 20_000),
  })

  return (
    <Card as="section" className="space-y-3" aria-labelledby="backup-heading">
      <div className="flex items-center justify-between gap-3">
        <h2 id="backup-heading" className="font-medium text-fg">
          Backups
        </h2>
        {backup.data && (
          <Badge tone={STATE_TONE[backup.data.newest.state]}>{STATE_LABEL[backup.data.newest.state]}</Badge>
        )}
      </div>

      {backup.isPending ? (
        <LoadingBlock size="sm" label="Reading backups" />
      ) : backup.isError ? (
        <ErrorState
          title="Backups could not be read"
          message={errorMessage(backup.error)}
          onRetry={() => void backup.refetch()}
        />
      ) : (
        <Body status={backup.data} />
      )}
    </Card>
  )
}
