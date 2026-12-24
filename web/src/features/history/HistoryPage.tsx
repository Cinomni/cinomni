import { useState } from 'react'
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { catalogApi, playbackApi } from '@/api/endpoints'
import type { HistoryEntry, Work } from '@/api/types'
import { PageHeader } from '@/components/PageHeader'
import { errorMessage } from '@/lib/api'
import { formatDuration, formatEpisodeCode, formatRelative, ticksToSeconds } from '@/lib/format'
import { workPath } from '@/lib/routes'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { ClockIcon, PlayIcon, TrashIcon } from '@/ui/icons'
import { Modal } from '@/ui/Modal'
import { Skeleton } from '@/ui/Skeleton'

const PAGE_SIZE = 30

/** What a viewer has watched, most recent first, with a way to forget an entry. */
export function HistoryPage() {
  const queryClient = useQueryClient()
  const [removing, setRemoving] = useState<{ entry: HistoryEntry; title: string } | null>(null)

  const history = useInfiniteQuery({
    queryKey: ['playback', 'history'],
    queryFn: ({ pageParam, signal }) => playbackApi.history(pageParam, PAGE_SIZE, signal),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
  })
  // The same read of the visible catalog the rest of the app shares: it names each entry's title.
  const works = useQuery({ queryKey: ['works', null], queryFn: () => catalogApi.list() })
  const workById = new Map((works.data ?? []).map((work) => [work.id, work]))

  const remove = useMutation({
    mutationFn: (assetId: string) => playbackApi.removeFromHistory([assetId]),
    onSuccess: async () => {
      setRemoving(null)
      await Promise.all(
        [
          ['playback', 'history'],
          ['playback', 'continue'],
          ['playback', 'in-progress'],
          ['playback', 'progress'],
          ['series'],
        ].map((queryKey) => queryClient.invalidateQueries({ queryKey })),
      )
    },
  })

  const entries = history.data?.pages.flatMap((page) => page.entries) ?? []

  return (
    <>
      <PageHeader title="Watch history" subtitle="What you have watched, most recent first." />

      {history.isPending ? (
        <div role="status" aria-label="Loading your history" className="space-y-3">
          <Skeleton className="h-16" />
          <Skeleton className="h-16" />
          <Skeleton className="h-16" />
        </div>
      ) : history.isError && !history.data ? (
        <ErrorState
          title="Your history could not be loaded"
          message={errorMessage(history.error)}
          onRetry={() => void history.refetch()}
        />
      ) : entries.length === 0 ? (
        <EmptyState
          icon={<ClockIcon className="size-9" />}
          title="Nothing watched yet"
          description="Titles you watch show up here, so you can find them again or take them off the list."
        />
      ) : (
        <>
          <ul className="divide-y divide-line-soft">
            {entries.map((entry) => (
              <HistoryRow
                key={entry.assetId}
                entry={entry}
                work={workById.get(entry.workId)}
                onRemove={(title) => setRemoving({ entry, title })}
              />
            ))}
          </ul>
          {history.hasNextPage && (
            <div className="mt-6 flex justify-center">
              <Button
                variant="subtle"
                loading={history.isFetchingNextPage}
                onClick={() => void history.fetchNextPage()}
              >
                Show older
              </Button>
            </div>
          )}
          {history.isFetchNextPageError && (
            <Alert tone="danger" className="mt-4">
              Older entries could not be loaded. Try again.
            </Alert>
          )}
        </>
      )}

      <Modal open={removing !== null} onClose={() => setRemoving(null)} title="Remove from your history">
        <div className="space-y-4">
          <p className="text-sm text-muted">
            {removing?.title} is taken off your history. That also forgets where you stopped and that you watched it.
            Nobody else is affected.
          </p>
          {remove.isError && <Alert tone="danger">{errorMessage(remove.error, 'It could not be removed.')}</Alert>}
          <div className="flex justify-end gap-2">
            <Button variant="subtle" onClick={() => setRemoving(null)}>
              Keep it
            </Button>
            <Button
              variant="danger"
              loading={remove.isPending}
              onClick={() => removing && remove.mutate(removing.entry.assetId)}
            >
              Remove
            </Button>
          </div>
        </div>
      </Modal>
    </>
  )
}

function titleOf(entry: HistoryEntry, work: Work | undefined): string {
  const name = work?.title ?? 'A title'
  return entry.seasonNumber != null && entry.episodeNumber != null
    ? `${name} · ${formatEpisodeCode(entry.seasonNumber, entry.episodeNumber)}`
    : name
}

function HistoryRow({
  entry,
  work,
  onRemove,
}: {
  entry: HistoryEntry
  work: Work | undefined
  onRemove: (title: string) => void
}) {
  const title = titleOf(entry, work)
  return (
    <li className="flex items-center gap-3 py-3">
      <div className="min-w-0 flex-1">
        <p className="truncate text-card text-fg">
          {work ? (
            <Link to={workPath(work)} className="hover:text-accent-strong">
              {title}
            </Link>
          ) : (
            title
          )}
        </p>
        <p className="mt-0.5 flex flex-wrap items-center gap-x-3 gap-y-1 text-meta text-faint">
          {entry.episodeTitle && <span className="truncate">{entry.episodeTitle}</span>}
          <span>{formatRelative(entry.watchedAt)}</span>
          {entry.playCount > 1 && <span>Watched {entry.playCount} times</span>}
          {entry.played ? (
            <Badge tone="success">Watched</Badge>
          ) : (
            entry.resumable && <Badge tone="accent">At {formatDuration(ticksToSeconds(entry.positionTicks))}</Badge>
          )}
        </p>
      </div>
      <Link
        to={`/watch/${entry.assetId}`}
        aria-label={`${entry.played ? 'Play again' : 'Play'} ${title}`}
        className="grid size-9 shrink-0 place-items-center rounded-full bg-elevated text-fg transition-colors hover:bg-accent hover:text-on-accent"
      >
        <PlayIcon className="ml-0.5 size-4" />
      </Link>
      <button
        type="button"
        onClick={() => onRemove(title)}
        aria-label={`Remove ${title} from your history`}
        className="grid size-9 shrink-0 place-items-center rounded-control text-muted transition-colors hover:bg-hover hover:text-danger focus-visible:outline-2 focus-visible:outline-accent"
      >
        <TrashIcon className="size-4" />
      </button>
    </li>
  )
}
