import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { administrationApi } from '@/api/endpoints'
import type { SetupChecklist, SetupStep, SetupStepState } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { SETUP_STEP_TEXT, setupReasonText } from './adminText'

export const setupQueryKey = ['operations', 'setup'] as const

const STATE_TONE: Record<SetupStepState, Tone> = {
  done: 'success',
  todo: 'warning',
  skipped: 'neutral',
  unavailable: 'neutral',
}

const STATE_LABEL: Record<SetupStepState, string> = {
  done: 'Done',
  todo: 'To do',
  skipped: 'Left for later',
  unavailable: 'Cannot tell',
}

function StepRow({
  step,
  busy,
  onDecide,
}: {
  step: SetupStep
  busy: boolean
  onDecide: (skipped: boolean) => void
}) {
  const text = SETUP_STEP_TEXT[step.id] ?? { title: step.id, hint: '' }
  const reason = step.state === 'todo' || step.state === 'unavailable' ? setupReasonText(step) : ''
  // The hint says what to do, so a step that is done has none: its title is already the whole statement.
  const explanation = step.state === 'done' ? '' : reason || text.hint

  return (
    <li className="flex flex-wrap items-start justify-between gap-x-4 gap-y-2 py-3">
      <div className="min-w-0 flex-1 basis-60 space-y-0.5">
        <p className="text-sm font-medium text-fg">{text.title}</p>
        {explanation && <p className="text-meta text-muted">{explanation}</p>}
      </div>
      <div className="flex shrink-0 items-center gap-2">
        <Badge tone={STATE_TONE[step.state]}>{STATE_LABEL[step.state]}</Badge>
        {step.state !== 'done' && (
          <Link to={step.link} className="text-meta text-accent underline-offset-4 hover:underline">
            Open
          </Link>
        )}
        {step.skippable && step.state === 'todo' && (
          <Button size="sm" variant="ghost" disabled={busy} onClick={() => onDecide(true)}>
            Later
          </Button>
        )}
        {step.state === 'skipped' && (
          <Button size="sm" variant="ghost" disabled={busy} onClick={() => onDecide(false)}>
            Take up again
          </Button>
        )}
      </div>
    </li>
  )
}

/**
 * The first-run checklist. Whether a step is done is the server's verdict from what the installation
 * holds; this card only shows it and carries the operator's decision to leave a step for later. It
 * disappears once nothing is left to do.
 */
export function SetupChecklistCard() {
  const queryClient = useQueryClient()
  const setup = useQuery({
    queryKey: setupQueryKey,
    queryFn: administrationApi.setup,
    refetchInterval: 30_000,
  })

  const decide = useMutation({
    mutationFn: ({ step, skipped }: { step: string; skipped: boolean }) => administrationApi.decideSetup(step, skipped),
    onSuccess: (checklist: SetupChecklist) => queryClient.setQueryData(setupQueryKey, checklist),
  })

  if (setup.isPending) return <LoadingBlock size="sm" label="Reading the setup checklist" />
  if (setup.isError) {
    return (
      <ErrorState
        title="The setup checklist could not be read"
        message={errorMessage(setup.error)}
        onRetry={() => void setup.refetch()}
      />
    )
  }

  const checklist = setup.data
  if (checklist.complete) return null

  const shown = checklist.steps.filter((step) => !(checklist.playbackOnly && step.group === 'acquisition' && step.state === 'skipped'))
  const remaining = checklist.steps.filter((step) => step.state === 'todo').length
  const mutating = decide.isPending

  return (
    <Card as="section" className="space-y-3" aria-labelledby="setup-heading">
      <div className="flex items-center justify-between gap-3">
        <h2 id="setup-heading" className="font-medium text-fg">
          Finish setting up
        </h2>
        <Badge tone={remaining > 0 ? 'warning' : 'neutral'}>
          {remaining === 1 ? '1 step left' : `${remaining} steps left`}
        </Badge>
      </div>
      <p className="text-sm text-muted">
        Play first: get your own media into the library, then add the rest when you want it. Each step is checked
        against the real installation, so one you did by hand shows as done.
      </p>

      {decide.isError && <Alert tone="danger">{errorMessage(decide.error, 'The decision could not be saved.')}</Alert>}

      {checklist.playbackOnlyByConfiguration ? (
        <Alert tone="info">
          This installation has no download engine, so finding and downloading titles is left out of this list.
          Starting it with an engine, as the install guide describes, brings those steps back.
        </Alert>
      ) : checklist.playbackOnly ? (
        <Alert tone="info">
          Playback only: finding and downloading titles is left out of this list. Nothing is removed and you can
          turn it back on at any time.
          <span className="mt-2 block">
            <Button
              size="sm"
              variant="subtle"
              disabled={mutating}
              onClick={() => decide.mutate({ step: 'playback_only', skipped: false })}
            >
              Add downloading back to the list
            </Button>
          </span>
        </Alert>
      ) : (
        <div className="flex flex-wrap items-center gap-3">
          <Button
            size="sm"
            variant="subtle"
            disabled={mutating}
            onClick={() => decide.mutate({ step: 'playback_only', skipped: true })}
          >
            I only want to play my own media
          </Button>
          <span className="text-meta text-faint">Leaves out indexers, the download engine, profiles and subtitles.</span>
        </div>
      )}

      <ul className="divide-y divide-line">
        {shown.map((step) => (
          <StepRow
            key={step.id}
            step={step}
            busy={mutating}
            onDecide={(skipped) => decide.mutate({ step: step.id, skipped })}
          />
        ))}
      </ul>
    </Card>
  )
}
