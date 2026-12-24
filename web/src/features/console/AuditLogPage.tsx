import { useInfiniteQuery } from '@tanstack/react-query'
import { administrationApi } from '@/api/endpoints'
import type { AuditLine } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { auditActionText } from './adminText'

function subject(line: AuditLine): string {
  const what = line.subjectLabel ?? line.subjectId
  return what ? `${line.subjectType.replace(/_/g, ' ')}: ${what}` : line.subjectType.replace(/_/g, ' ')
}

/**
 * The activity log: who changed what, newest first, administrative actions and setting changes
 * together. The server writes the lines and keeps secrets out of them; this page only reads.
 */
export function AuditLogPage() {
  const log = useInfiniteQuery({
    queryKey: ['operations', 'audit'],
    queryFn: ({ pageParam }) => administrationApi.audit(pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
  })

  const lines = log.data?.pages.flatMap((page) => page.items) ?? []

  return (
    <Card as="section" className="space-y-3" aria-labelledby="activity-heading">
      <h2 id="activity-heading" className="font-medium text-fg">
        Activity log
      </h2>
      <p className="text-sm text-muted">
        Changes made by administrators, newest first: accounts, settings, indexers, channels, access, backups and
        cleanups. Values of secrets are never recorded.
      </p>

      {log.isPending ? (
        <LoadingBlock size="sm" label="Reading the activity log" />
      ) : log.isError ? (
        <ErrorState title="The activity log could not be read" message={errorMessage(log.error)} onRetry={() => void log.refetch()} />
      ) : lines.length === 0 ? (
        <EmptyState title="Nothing recorded yet" description="Administrative changes appear here as they are made." className="py-10" />
      ) : (
        <>
          <ul className="divide-y divide-line">
            {lines.map((line) => (
              <li key={`${line.source}-${line.id}`} className="flex flex-wrap items-start justify-between gap-x-4 gap-y-1 py-2.5">
                <div className="min-w-0 flex-1 basis-60 space-y-0.5">
                  <p className="text-sm text-fg">{auditActionText(line.action)}</p>
                  <p className="break-words text-meta text-muted">
                    {subject(line)}
                    {line.detail && ` · ${line.detail}`}
                  </p>
                </div>
                <div className="flex shrink-0 items-center gap-2 text-meta text-muted">
                  {line.outcome !== 'Succeeded' && <Badge tone="danger">{line.outcome}</Badge>}
                  <time dateTime={line.at}>{formatDateTime(line.at)}</time>
                </div>
              </li>
            ))}
          </ul>
          {log.hasNextPage && (
            <Button variant="subtle" loading={log.isFetchingNextPage} onClick={() => void log.fetchNextPage()}>
              Show older
            </Button>
          )}
          {log.isFetchNextPageError && <p className="text-meta text-danger">Older lines could not be read. Try again.</p>}
        </>
      )}
    </Card>
  )
}
