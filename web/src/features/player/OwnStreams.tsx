import { useMutation, useQuery } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { HeldStream } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatRelative } from '@/lib/format'
import { Button } from '@/ui/Button'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { useTitleInfo } from './useTitleInfo'

/** How often the list is read again: one left behind by a closed device leaves it by itself. */
const REFRESH_MS = 15_000
/** A player on the screen reports every ten seconds, so only a silence this long is worth telling. */
const SILENT_SECONDS = 60

/**
 * For the screen that says no stream is free: the viewer's own streams that hold a slot, each with a way to
 * end it. When the slots are other people's it says no more than that they are not this viewer's.
 */
export function OwnStreams({ onEnded }: { onEnded: () => void }) {
  const streams = useQuery({
    queryKey: ['playback', 'streams'],
    queryFn: ({ signal }) => playbackApi.streams(signal),
    refetchInterval: REFRESH_MS,
  })

  if (streams.isPending) return <LoadingBlock label="Looking for your own streams" />
  if (streams.isError) {
    return (
      <p className="max-w-md px-4 text-center text-meta text-muted">
        Your own streams could not be listed. {errorMessage(streams.error)}
      </p>
    )
  }
  if (streams.data.length === 0) {
    return (
      <p className="max-w-md px-4 text-center text-meta text-muted">
        None of them is yours. One is free again as soon as somebody stops watching.
      </p>
    )
  }

  return (
    <section aria-label="Your streams" className="w-full max-w-md space-y-2 px-4">
      <p className="text-center text-meta text-muted">
        {streams.data.length === 1 ? 'This one is yours:' : 'These are yours:'}
      </p>
      <ul className="space-y-2">
        {streams.data.map((stream) => (
          <OwnStream key={stream.sessionId} stream={stream} onEnded={onEnded} />
        ))}
      </ul>
    </section>
  )
}

function OwnStream({ stream, onEnded }: { stream: HeldStream; onEnded: () => void }) {
  const title = useTitleInfo(stream.assetId)
  const end = useMutation({ mutationFn: () => playbackApi.endStream(stream.sessionId), onSuccess: onEnded })
  const label = title.data?.label ?? (title.isError ? 'A title that is not available any more' : 'Looking up the title')

  return (
    <li className="flex items-center gap-3 rounded-control bg-surface px-3 py-2">
      <div className="min-w-0 flex-1">
        <p className="truncate text-card">{label}</p>
        <p className="text-meta text-muted">{activity(stream)}</p>
        {end.isError && (
          <p role="alert" className="text-meta text-danger">
            {errorMessage(end.error, 'It could not be ended.')}
          </p>
        )}
      </div>
      <Button
        variant="subtle"
        size="sm"
        loading={end.isPending}
        onClick={() => end.mutate()}
        aria-label={`End and play here: ${label}`}
      >
        End and play here
      </Button>
    </li>
  )
}

/** "Paused · started 40m ago · nothing heard from it for 3 min": enough to tell a player in use from one left behind. */
function activity({ isPaused, startedAt, silentSeconds }: HeldStream): string {
  const parts = [isPaused ? 'Paused' : 'Playing', `started ${formatRelative(startedAt)}`]
  if (silentSeconds >= SILENT_SECONDS) parts.push(`nothing heard from it for ${Math.floor(silentSeconds / 60)} min`)
  return parts.join(' · ')
}
