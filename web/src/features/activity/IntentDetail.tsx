import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { acquisitionApi, decisionApi, monitoringApi } from '@/api/endpoints'
import type {
  AcquisitionAttempt,
  AcquisitionIntentSummary,
  AttemptRelease,
  AttemptState,
  StateHistoryEntry,
  TargetExclusion,
} from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { failureClassLabel, failureClassTone, codeText } from '@/lib/recovery'
import { intentTone } from '@/lib/status'
import { InteractiveSearchDialog } from '@/features/search/InteractiveSearchDialog'
import { ReleaseSource } from '@/features/search/ReleaseSource'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { Checkbox } from '@/ui/Checkbox'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { GoalStatus } from './GoalStatus'

const ATTEMPT_TONE: Record<AttemptState, Tone> = {
  Started: 'neutral',
  Downloading: 'info',
  Imported: 'success',
  FailedDownload: 'danger',
  FailedImport: 'danger',
}

/**
 * Why an intent has (or has not) put a title in the library: its state and attempt budget as the
 * backend decided them, the attempt trail as evidence, and the state-history transitions.
 *
 * This never recomputes the intent's state from its attempts — the backend already made that call,
 * and the attempts here are only the record of what it tried.
 */
export function IntentDetail({
  intentId,
  title,
  open,
  onClose,
}: {
  intentId: string
  title: string
  open: boolean
  onClose: () => void
}) {
  const { data, isPending, isError, error, refetch } = useQuery({
    queryKey: ['intents', intentId],
    queryFn: () => acquisitionApi.intent(intentId),
    enabled: open,
  })

  return (
    <Modal open={open} onClose={onClose} title={`Attempts — ${title}`} placement="side">
      {isPending ? (
        <LoadingBlock size="md" label="Loading attempts" />
      ) : isError ? (
        <ErrorState
          title="Could not load this intent"
          message={errorMessage(error)}
          onRetry={() => void refetch()}
        />
      ) : (
        <div className="space-y-5">
          <IntentSummary intent={data.intent} title={title} />
          <Exclusions intent={data.intent} />
          <AttemptList attempts={data.attempts} />
          <HistoryList history={data.history} />
        </div>
      )}
    </Modal>
  )
}

/** The states a goal can be retried from: the backend refuses the others, so the button is not offered. */
const RETRYABLE = new Set<AcquisitionIntentSummary['state']>(['Searching', 'Exhausted'])
/** The states with an attempt in progress that can be called off; the backend answers 409 for the others. */
const CANCELLABLE = new Set<AcquisitionIntentSummary['state']>(['CandidateSelected', 'Downloading', 'Importing'])

function IntentSummary({ intent, title }: { intent: AcquisitionIntentSummary; title: string }) {
  const isExhausted = intent.state === 'Exhausted'
  const isAvailable = intent.state === 'Available'
  const isCancelled = intent.state === 'Cancelled'
  // A release can be chosen by hand in any state where the goal still wants one.
  const canChoose = !isAvailable && !isCancelled
  const [choosing, setChoosing] = useState(false)

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center gap-2">
        <Badge tone={intentTone[intent.state]}>{intent.state}</Badge>
        <span className="text-sm text-muted">
          Attempt {intent.attemptCount} of {intent.maxAttempts}
        </span>
      </div>

      {isCancelled ? (
        <Alert tone="info">This title was removed from the catalog, so nothing more will be tried for it.</Alert>
      ) : isExhausted ? (
        <Alert tone="danger" title="Stopped retrying">
          This goal used all {intent.maxAttempts} of its allowed attempts, or kept failing for reasons outside
          the release, and will not search again on its own until somebody retries it. See what it last ran
          into and each attempt below.
        </Alert>
      ) : !isAvailable ? (
        <Alert tone="info">
          Still retrying: {intent.attemptCount} of {intent.maxAttempts} attempts used so far. Only a failure that
          is the release&apos;s own uses one.
        </Alert>
      ) : null}

      <GoalStatus intent={intent} />

      {(RETRYABLE.has(intent.state) || CANCELLABLE.has(intent.state) || canChoose) && (
        <div className="flex flex-wrap items-start gap-2">
          {RETRYABLE.has(intent.state) && <RetryNow intent={intent} />}
          {CANCELLABLE.has(intent.state) && <CancelAttempt intent={intent} />}
          {canChoose && (
            <Button size="sm" variant="subtle" onClick={() => setChoosing(true)}>
              Choose another release
            </Button>
          )}
        </div>
      )}

      {choosing && (
        <InteractiveSearchDialog targetId={intent.targetId} title={title} open onClose={() => setChoosing(false)} />
      )}
    </div>
  )
}

/**
 * Calls off the attempt in progress. The transfer goes, the goal goes back to searching, and meanwhile it
 * takes only a release somebody chooses. Whether the release itself is set aside is the person's call:
 * a download that was merely slow should come back, one that was fake should not.
 */
function CancelAttempt({ intent }: { intent: AcquisitionIntentSummary }) {
  const queryClient = useQueryClient()
  const [confirming, setConfirming] = useState(false)
  const [excludeRelease, setExcludeRelease] = useState(false)
  const cancel = useMutation({
    mutationFn: () => acquisitionApi.cancelAttempt(intent.id, excludeRelease),
    onSuccess: () => {
      setConfirming(false)
      for (const key of [['intents'], ['downloads'], ['attention'], ['imports'], ['evaluations']]) {
        void queryClient.invalidateQueries({ queryKey: key })
      }
    },
  })

  function close() {
    setConfirming(false)
    setExcludeRelease(false)
    cancel.reset()
  }

  return (
    <>
      <Button size="sm" variant="danger" onClick={() => setConfirming(true)}>
        Cancel this attempt
      </Button>
      <Modal open={confirming} onClose={close} title="Cancel this attempt">
        <div className="space-y-4">
          <p className="text-sm text-fg">
            The {intent.state === 'Importing' ? 'import' : 'download'} in progress is called off and its transfer is
            removed. The goal goes back to searching by itself later; until then it only takes a release you choose.
          </p>
          <Checkbox
            label="This release is bad: never offer it for this title again"
            checked={excludeRelease}
            onChange={(event) => setExcludeRelease(event.target.checked)}
          />
          <p className="text-meta text-muted">
            {excludeRelease
              ? 'It counts as one of the goal’s attempts, and the release is held back from this title.'
              : 'It costs no attempt and the release can be chosen again.'}
          </p>
          {cancel.isError && <Alert tone="danger">{errorMessage(cancel.error, 'The attempt could not be called off.')}</Alert>}
          <div className="flex justify-end gap-2">
            <Button variant="ghost" onClick={close} disabled={cancel.isPending}>
              Keep it
            </Button>
            <Button variant="danger" loading={cancel.isPending} onClick={() => cancel.mutate()}>
              Cancel attempt
            </Button>
          </div>
        </div>
      </Modal>
    </>
  )
}

/** Releases held back from this goal's target after a failed attempt, each of which can be let back in. */
function Exclusions({ intent }: { intent: AcquisitionIntentSummary }) {
  const queryClient = useQueryClient()
  const exclusions = useQuery({
    queryKey: ['decision', 'exclusions', intent.targetId],
    queryFn: () => decisionApi.exclusions(intent.targetId),
  })
  const lift = useMutation({
    mutationFn: (exclusion: TargetExclusion) => decisionApi.liftExclusion(exclusion.id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['decision', 'exclusions', intent.targetId] })
    },
  })

  if (exclusions.isPending) return null
  if (exclusions.isError) {
    return (
      <Alert tone="warning">{errorMessage(exclusions.error, 'The releases held back could not be read.')}</Alert>
    )
  }
  if (exclusions.data.length === 0) return null

  return (
    <section>
      <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted">Releases held back</h3>
      <p className="mb-2 text-xs text-faint">
        A release whose own failure ended an attempt is not offered to this title again. Letting it back in is
        safe; the goal still judges it like any other.
      </p>
      <ul className="space-y-2">
        {exclusions.data.map((exclusion) => (
          <Card as="li" key={exclusion.id} padding="sm" className="flex flex-wrap items-center justify-between gap-2">
            <div className="min-w-0">
              <p className="break-all font-mono text-xs text-fg">{exclusion.releaseGuid}</p>
              <p className="break-words text-xs text-muted">
                {exclusion.reason} · {formatDateTime(exclusion.createdAt)}
              </p>
            </div>
            <Button
              size="sm"
              variant="subtle"
              loading={lift.isPending && lift.variables?.id === exclusion.id}
              onClick={() => lift.mutate(exclusion)}
            >
              Let it back in
              <span className="sr-only"> {exclusion.releaseGuid}</span>
            </Button>
          </Card>
        ))}
      </ul>
      {lift.isError && <Alert tone="danger" className="mt-2">{errorMessage(lift.error, 'It could not be let back in.')}</Alert>}
    </section>
  )
}

/**
 * Try again now: the backend reopens an exhausted goal with a fresh budget, then Monitoring runs a search
 * for its target. In that order — a search for a goal that cannot take a release would find one and drop it.
 */
function RetryNow({ intent }: { intent: AcquisitionIntentSummary }) {
  const queryClient = useQueryClient()
  const retry = useMutation({
    mutationFn: async () => {
      await acquisitionApi.retry(intent.id)
      await monitoringApi.searchTarget(intent.targetId)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['intents'] })
    },
  })

  return (
    <div className="space-y-2">
      <Button size="sm" loading={retry.isPending} disabled={retry.isSuccess} onClick={() => retry.mutate()}>
        Retry now
      </Button>
      {retry.isSuccess && (
        <p className="text-xs text-muted">
          Searching again. The search runs in the background; this view updates when a release is chosen.
        </p>
      )}
      {retry.isError && <Alert tone="danger">{errorMessage(retry.error, 'Could not retry this title.')}</Alert>}
    </div>
  )
}

/**
 * The most recent attempt is shown first (highest ordinal first). This view exists to answer "why is
 * this title still not here", and that answer is almost always in the latest attempt — an operator
 * should not have to scan past every earlier try to find it.
 */
function AttemptList({ attempts }: { attempts: AcquisitionAttempt[] }) {
  if (attempts.length === 0) {
    return (
      <section>
        <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted">Attempts</h3>
        <p className="text-sm text-muted">No attempt has been made yet.</p>
      </section>
    )
  }

  const ordered = [...attempts].sort((a, b) => b.ordinal - a.ordinal)

  return (
    <section>
      <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted">
        Attempts, most recent first
      </h3>
      <ul className="space-y-2">
        {ordered.map((attempt) => (
          <AttemptCard key={attempt.id} attempt={attempt} />
        ))}
      </ul>
    </section>
  )
}

function AttemptCard({ attempt }: { attempt: AcquisitionAttempt }) {
  return (
    <Card as="li" padding="sm" className="space-y-1.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm font-medium text-fg">Attempt {attempt.ordinal}</span>
        <span className="flex flex-wrap items-center gap-1.5">
          {attempt.failureClass && (
            <Badge tone={failureClassTone[attempt.failureClass]}>{failureClassLabel[attempt.failureClass]}</Badge>
          )}
          <Badge tone={ATTEMPT_TONE[attempt.state]}>{attempt.state}</Badge>
        </span>
      </div>
      {attempt.release ? (
        <ReleaseLine release={attempt.release} />
      ) : (
        <p className="break-all font-mono text-xs text-muted">{attempt.releaseGuid}</p>
      )}
      <div className="flex flex-wrap gap-x-4 gap-y-0.5 text-xs text-faint">
        <span>Started {formatDateTime(attempt.startedAt)}</span>
        <span>Closed {attempt.closedAt ? formatDateTime(attempt.closedAt) : '—'}</span>
      </div>
      {attempt.failureReason && (
        // Rendered in full, not truncated: the failure reason is the point of this whole view.
        <p className="whitespace-pre-wrap break-words text-sm text-danger">{attempt.failureReason}</p>
      )}
      {attempt.failureCode && (
        <p className="break-all font-mono text-xs text-faint">
          {attempt.failureCode}
          {codeText(attempt.failureCode) ? ` · ${codeText(attempt.failureCode)}` : ''}
        </p>
      )}
    </Card>
  )
}

/** What the attempt tried, as the indexer described it: the title, where it came from, and its swarm. */
function ReleaseLine({ release }: { release: AttemptRelease }) {
  return (
    <div className="space-y-0.5">
      <p className="break-words font-mono text-xs text-fg">{release.title}</p>
      <ReleaseSource indexerName={release.indexerName} seeders={release.seeders} leechers={release.leechers} />
    </div>
  )
}

function HistoryList({ history }: { history: StateHistoryEntry[] }) {
  if (history.length === 0) {
    return (
      <section>
        <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted">State history</h3>
        <p className="text-sm text-muted">No state transition has been recorded yet.</p>
      </section>
    )
  }

  return (
    <section>
      <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted">State history</h3>
      <ol className="space-y-2 border-l border-line pl-3">
        {history.map((entry) => (
          <li key={entry.seq} className="text-sm">
            <span className="text-fg">
              {entry.from} → {entry.to}
            </span>
            <span className="ml-2 text-xs text-faint">
              {entry.trigger} · {formatDateTime(entry.occurredAt)}
            </span>
            {entry.note && <p className="mt-0.5 text-xs text-muted">{entry.note}</p>}
          </li>
        ))}
      </ol>
    </section>
  )
}
