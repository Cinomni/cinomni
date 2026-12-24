import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { administrationApi } from '@/api/endpoints'
import type { BackupSet, BackupStatus } from '@/api/types'
import { ApiError, errorMessage } from '@/lib/api'
import { formatBytes, formatDateTime, formatRelative } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { Disclosure } from '@/ui/Disclosure'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { backupReasonText } from './adminText'
import { setupQueryKey } from './SetupChecklistCard'

export const backupQueryKey = ['operations', 'backup'] as const

const VERIFICATION_TONE: Record<string, Tone> = { verified: 'success', failed: 'danger', never: 'neutral' }
const VERIFICATION_LABEL: Record<string, string> = {
  verified: 'Checked and good',
  failed: 'Check failed',
  never: 'Not checked',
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

function Body({ status }: { status: BackupStatus }) {
  const queryClient = useQueryClient()

  const start = useMutation({
    mutationFn: administrationApi.startBackup,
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
          <dt className="text-faint">Last good backup</dt>
          <dd className="text-fg">
            {status.lastSuccess
              ? `${formatRelative(status.lastSuccess.at)}${status.lastSuccess.sizeBytes ? `, ${formatBytes(status.lastSuccess.sizeBytes)}` : ''}`
              : 'None yet'}
          </dd>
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
        <Button loading={running} disabled={running} onClick={() => start.mutate()}>
          Back up now
        </Button>
        {start.isSuccess && !status.running && (
          <span className="text-meta text-faint" role="status">
            Started. It usually takes a few seconds.
          </span>
        )}
      </div>

      <div>
        <h3 className="text-sm font-medium text-fg">Backup sets</h3>
        {status.sets.length === 0 ? (
          <p className="py-2 text-meta text-muted">
            There is no set yet. Use Back up now, then check it so you know it can be restored.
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
        <Disclosure title="Recent attempts">
          <ul className="divide-y divide-line text-sm">
            {status.recentRuns.map((run) => (
              <li key={`${run.startedAt}-${run.trigger}`} className="flex flex-wrap justify-between gap-2 py-1.5">
                <span className="text-fg">
                  {formatDateTime(run.startedAt)} <span className="text-faint">· {run.trigger}</span>
                </span>
                <span className={run.outcome === 'Succeeded' ? 'text-success' : 'text-muted'}>
                  {run.outcome === 'Succeeded' ? 'Succeeded' : run.reasonCode ? backupReasonText(run.reasonCode) : run.outcome}
                </span>
              </li>
            ))}
          </ul>
        </Disclosure>
      )}

      <Disclosure title="What is not covered, and how to restore">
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
            Restoring replaces the whole database and is done from the command line with the application stopped. The
            steps are in <span className="font-mono">docs/administration/backup-and-restore.md</span> and in
            DEPLOYMENT.md, under Restoring.
          </p>
        </div>
      </Disclosure>
    </>
  )
}

/**
 * Backups: how old the last good one is, what went wrong with the last attempt and what to do about it,
 * a manual backup and the check of a set. The server decides everything — whether a run may start, why
 * it failed, whether a set is good — and this card shows it. It never offers a download or a path.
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
          <Badge tone={backup.data.lastSuccess ? (backup.data.lastFailure && !backup.data.lastFailure.recoveredSince ? 'warning' : 'success') : 'warning'}>
            {backup.data.lastSuccess ? (backup.data.lastFailure && !backup.data.lastFailure.recoveredSince ? 'Last attempt failed' : 'Backed up') : 'No backup yet'}
          </Badge>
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
