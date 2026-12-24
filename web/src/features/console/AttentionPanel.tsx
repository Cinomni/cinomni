import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { api, errorMessage } from '@/lib/api'
import type { AttentionAction, AttentionItem, AttentionKind } from '@/api/types'
import { formatDateTime, formatRelative } from '@/lib/format'
import { codeText, formatDue } from '@/lib/recovery'
import { Badge } from '@/ui/Badge'
import { Button, ButtonLink } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Alert } from '@/ui/Alert'
import { attentionQueryKey, useAttention } from './useAttention'

const KIND_LABEL: Record<AttentionKind, string> = {
  goal_exhausted: 'Gave up',
  import_needs_person: 'Import',
  transfer_stalled: 'Stalled download',
  indexer_down: 'Indexer',
  storage_paused: 'Storage',
  backup_failing: 'Backup',
  command_failed: 'Background task',
}

/**
 * Everything that needs a person, in one place: what happened, why, since when, what the system does
 * about it without anybody, and the one thing to do. It replaces no page; each item points at the page
 * that deals with it. An empty list is the good news, and says so.
 */
export function AttentionPanel() {
  const attention = useAttention(true)

  return (
    <Card as="section" aria-labelledby="attention-heading" className="space-y-3">
      <div className="flex items-center justify-between gap-3">
        <h2 id="attention-heading" className="font-medium text-fg">
          Needs attention
        </h2>
        {attention.data && (
          <Badge tone={attention.data.count === 0 ? 'success' : 'warning'}>
            {attention.data.count === 0 ? 'All clear' : attention.data.count}
          </Badge>
        )}
      </div>

      {attention.isPending ? (
        <LoadingBlock size="sm" label="Looking for what needs attention" />
      ) : attention.isError ? (
        <ErrorState
          title="What needs attention could not be read"
          message={errorMessage(attention.error)}
          onRetry={() => void attention.refetch()}
        />
      ) : attention.data.items.length === 0 ? (
        <EmptyState
          title="Nothing needs you"
          description="No goal has given up, no import is waiting for a decision, and nothing is stuck. What is waiting for a disk or an indexer is tried again by itself."
        />
      ) : (
        <ul className="divide-y divide-line">
          {attention.data.items.map((item) => (
            <AttentionRow key={item.key} item={item} />
          ))}
        </ul>
      )}
    </Card>
  )
}

function AttentionRow({ item }: { item: AttentionItem }) {
  const known = codeText(item.code)
  return (
    <li className="space-y-1.5 py-3">
      <div className="flex flex-wrap items-center gap-2">
        <Badge tone={item.severity === 'Error' ? 'danger' : 'warning'}>{KIND_LABEL[item.kind]}</Badge>
        <h3 className="min-w-0 break-words text-card font-medium text-fg">{item.title}</h3>
      </div>
      <p className="break-words text-meta text-muted">
        {item.cause}
        {known && known !== item.cause ? ` ${known}.` : ''}
      </p>
      <p className="break-words text-meta text-muted">
        <span className="text-faint">Next: </span>
        {item.next}
        {item.nextAt && <span className="text-faint"> ({formatDue(item.nextAt)})</span>}
      </p>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-meta text-faint" title={item.since ? formatDateTime(item.since) : undefined}>
          {item.since ? `Since ${formatRelative(item.since)}` : 'Since an unknown time'}
        </p>
        {item.action && <ItemAction action={item.action} label={item.title} />}
      </div>
    </li>
  )
}

function ItemAction({ action, label }: { action: AttentionAction; label: string }) {
  if (action.kind === 'link') {
    return (
      <ButtonLink to={action.target} size="sm" variant="subtle">
        {action.label}
        <span className="sr-only"> for {label}</span>
      </ButtonLink>
    )
  }
  // Only a call into this API is made; anything else a server might describe is not a button.
  return action.target.startsWith('/api/') ? <PostAction action={action} label={label} /> : null
}

/** An action the server describes as a call to make: it is made as given, and the list is re-read after. */
function PostAction({ action, label }: { action: AttentionAction; label: string }) {
  const queryClient = useQueryClient()
  const [done, setDone] = useState(false)
  const run = useMutation({
    mutationFn: () => api.post<void>(action.target),
    onSuccess: () => {
      setDone(true)
      void queryClient.invalidateQueries({ queryKey: attentionQueryKey })
      void queryClient.invalidateQueries({ queryKey: ['operations'] })
    },
  })
  return (
    <div className="flex flex-col items-end gap-1">
      <Button size="sm" variant="subtle" loading={run.isPending} disabled={done} onClick={() => run.mutate()}>
        {done ? 'Queued' : action.label}
        <span className="sr-only"> for {label}</span>
      </Button>
      {run.isError && <Alert tone="danger">{errorMessage(run.error, 'It could not be done.')}</Alert>}
    </div>
  )
}
