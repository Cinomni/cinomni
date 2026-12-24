import { useMutation, useQueryClient } from '@tanstack/react-query'
import { discoveryApi } from '@/api/endpoints'
import type { IndexerSummary } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatDateTime, formatRelative } from '@/lib/format'
import { codeText, formatDue } from '@/lib/recovery'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'

/**
 * How an indexer has been answering real searches, which a one-off test does not say. A failing one
 * is left out of searches while it backs off; the line says since when, for how long, and offers the
 * test that clears the wait when it passes. It never shows the indexer's address or the error text.
 */
export function IndexerHealthLine({ indexer }: { indexer: IndexerSummary }) {
  const queryClient = useQueryClient()
  const test = useMutation({
    mutationFn: () => discoveryApi.testIndexer(indexer.id),
    onSuccess: () => {
      for (const key of [['indexers'], ['attention']]) void queryClient.invalidateQueries({ queryKey: key })
    },
  })
  const health = indexer.health
  if (!indexer.enabled || !health) return null

  const failing = health.consecutiveFailures > 0
  const backingOff = health.nextAttemptAt !== null && new Date(health.nextAttemptAt).getTime() > Date.now()
  const code = health.lastFailureCode
  const codeWords = codeText(code)

  return (
    <div className="flex min-w-0 flex-col gap-1">
      <div className="flex min-w-0 flex-wrap items-center gap-2">
        <span className="text-faint">Searches</span>
        <Badge tone={health.degraded ? 'warning' : failing ? 'info' : 'success'}>
          {health.degraded ? 'Not answering' : failing ? 'One failed' : 'Answering'}
        </Badge>
        {health.lastSuccessAt && !failing && (
          <span className="text-muted">last answered {formatRelative(health.lastSuccessAt)}</span>
        )}
        {failing && (
          <span className="text-muted">
            {health.consecutiveFailures} in a row failed
            {health.lastFailureAt ? `, the last ${formatRelative(health.lastFailureAt)}` : ''}
            {code ? ` (${codeWords ?? code})` : ''}
          </span>
        )}
        {failing && (
          <Button size="sm" variant="subtle" loading={test.isPending} onClick={() => test.mutate()}>
            Test now
            <span className="sr-only"> {indexer.name}</span>
          </Button>
        )}
      </div>
      {failing && (
        <p className="text-muted">
          {backingOff && health.nextAttemptAt
            ? `Searches leave it out until ${formatDateTime(health.nextAttemptAt)} (${formatDue(health.nextAttemptAt)}), then ask it again. A test that passes clears the wait.`
            : 'The next search asks it again.'}
        </p>
      )}
      {test.isSuccess && !test.data.succeeded && (
        <Alert tone="warning">The test failed too{test.data.code ? ` (${test.data.code})` : ''}. It stays out of searches while it backs off.</Alert>
      )}
      {test.isError && <Alert tone="danger">{errorMessage(test.error, 'The indexer could not be tested.')}</Alert>}
    </div>
  )
}
