import type { AcquisitionIntentSummary, GoalFailure } from '@/api/types'
import { formatRelative } from '@/lib/format'
import { failureClassConsequence, failureClassLabel, failureClassTone, failureText, formatDue, goalActionLabel } from '@/lib/recovery'
import { Badge } from '@/ui/Badge'

/** Whether the goal has anything to say beyond its state: a failure still on record, or a next step. */
export function hasGoalStatus(intent: AcquisitionIntentSummary): boolean {
  if (intent.state === 'Available' || intent.state === 'Cancelled') return false
  return Boolean(intent.lastFailure) || (intent.nextAction !== undefined && intent.nextAction !== 'None')
}

/** What the goal does next, said as a sentence: the action, and when, if it has a time. */
export function nextStepText(intent: AcquisitionIntentSummary): string | null {
  if (intent.state === 'Exhausted') return 'Nothing, until somebody retries it.'
  const action = intent.nextAction
  if (!action || action === 'None') return null
  const label = goalActionLabel[action]
  return intent.nextActionAt ? `${label} ${formatDue(intent.nextActionAt)}.` : `${label}.`
}

/**
 * Why a goal is not further on and what it does about it: the last failure with whose fault it was, and
 * the next automatic step with its time. Both come from the server, which decides them; this only says
 * them. `compact` is the one-line form for a list row.
 */
export function GoalStatus({ intent, compact = false }: { intent: AcquisitionIntentSummary; compact?: boolean }) {
  const failure = intent.state === 'Available' || intent.state === 'Cancelled' ? null : (intent.lastFailure ?? null)
  const next = nextStepText(intent)
  if (!failure && !next) return null

  return (
    <div className="space-y-1 text-meta">
      {failure && <FailureLine failure={failure} compact={compact} outside={intent.outsideFailures ?? 0} />}
      {next && (
        <p className="text-muted">
          <span className="text-faint">Next: </span>
          {next}
        </p>
      )}
    </div>
  )
}

function FailureLine({ failure, compact, outside }: { failure: GoalFailure; compact: boolean; outside: number }) {
  return (
    <div>
      <p className="flex flex-wrap items-center gap-x-2 gap-y-1 text-fg">
        <Badge tone={failureClassTone[failure.class]}>{failureClassLabel[failure.class]}</Badge>
        <span className="min-w-0 break-words">{failureText(failure)}</span>
        <span className="text-faint">{formatRelative(failure.at)}</span>
      </p>
      {!compact && (
        <p className="mt-1 text-muted">
          {failureClassConsequence[failure.class]}
          {outside > 1 ? ` It has happened ${outside} times in a row.` : ''}
        </p>
      )}
    </div>
  )
}
