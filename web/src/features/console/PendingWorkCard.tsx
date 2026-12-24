import { useQuery } from '@tanstack/react-query'
import { Link } from 'react-router'
import { operationsApi } from '@/api/endpoints'
import { errorMessage } from '@/lib/api'
import { Badge } from '@/ui/Badge'
import { Card } from '@/ui/Card'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'

/** Work waiting to be done, at a glance. The Operations page has the detail. */
export function PendingWorkCard() {
  const queue = useQuery({
    queryKey: ['operations', 'queue'],
    queryFn: operationsApi.queue,
    refetchInterval: 15_000,
  })

  return (
    <Card as="section" className="space-y-3" aria-labelledby="pending-heading">
      <div className="flex items-center justify-between gap-3">
        <h2 id="pending-heading" className="font-medium text-fg">
          Pending work
        </h2>
        <Link to="/console/operations" className="text-meta text-accent underline-offset-4 hover:underline">
          Operations
        </Link>
      </div>
      {queue.isPending ? (
        <LoadingBlock size="sm" label="Reading the queue" />
      ) : queue.isError ? (
        <ErrorState title="The queue could not be read" message={errorMessage(queue.error)} onRetry={() => void queue.refetch()} />
      ) : (
        <>
          <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-3">
            <div>
              <dt className="text-faint">Waiting</dt>
              <dd className="text-fg">{(queue.data.commandsByState.Queued ?? 0).toLocaleString()}</dd>
            </div>
            <div>
              <dt className="text-faint">Running</dt>
              <dd className="text-fg">{(queue.data.commandsByState.Running ?? 0).toLocaleString()}</dd>
            </div>
            <div>
              <dt className="text-faint">Failed</dt>
              <dd className="flex items-center gap-2 text-fg">
                {(queue.data.commandsByState.Failed ?? 0).toLocaleString()}
                {(queue.data.commandsByState.Failed ?? 0) > 0 && <Badge tone="warning">Look at Operations</Badge>}
              </dd>
            </div>
          </dl>
          {queue.data.outboxPending > 0 && (
            <p className="text-meta text-muted">{queue.data.outboxPending === 1 ? '1 message is' : `${queue.data.outboxPending.toLocaleString()} messages are`} waiting to be delivered.</p>
          )}
        </>
      )}
    </Card>
  )
}
