import { useCallback, useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from 'react-router'
import { playbackApi } from '@/api/endpoints'
import type { NextUpEpisode } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatEpisodeCode } from '@/lib/format'
import { Button } from '@/ui/Button'
import { Spinner } from '@/ui/Spinner'

/** How long the next episode waits before it starts by itself. */
export const AUTOPLAY_SECONDS = 10

/**
 * Files whose automatic start the viewer cancelled, for as long as this tab lives. "Cancel" means this
 * episode does not start the next one by itself again, however many times it ends; choosing Next by hand
 * afterwards still works.
 */
const cancelledAutoplay = new Set<string>()

/** Forgets every cancellation; tests start from a clean tab. */
export function resetCancelledAutoplay(): void {
  cancelledAutoplay.clear()
}

export interface EndOfPlaybackProps {
  /** The file that just ended. */
  assetId: string
  /** What the viewer was watching, for the sentence that says it is over. */
  title: string | undefined
  backHref: string
  backLabel: string
  /** The viewer's own setting: start the next episode by itself. */
  autoplay: boolean
  /** Opens the next episode. Called at most once for this card. */
  onPlayNext: (next: NextUpEpisode) => void
  /** Plays this file again from the beginning. */
  onReplay: () => void
}

/**
 * What the player shows when a file ends. For a series with something after it: the next episode, with a
 * countdown and a way to cancel it (Esc as well) or to start it at once. Without one — a film, the last
 * episode — an honest end: it is over, with a way back and a way to watch again. The answer comes from
 * the server for this file, so it does not depend on the last progress report having landed.
 */
export function EndOfPlayback({
  assetId,
  title,
  backHref,
  backLabel,
  autoplay,
  onPlayNext,
  onReplay,
}: EndOfPlaybackProps) {
  const next = useQuery({
    queryKey: ['playback', 'next-after', assetId],
    queryFn: async () => (await playbackApi.nextAfter(assetId)) ?? null,
    staleTime: 0,
    gcTime: 0,
    retry: false,
  })
  const [cancelled, setCancelled] = useState(() => cancelledAutoplay.has(assetId))
  const started = useRef(false)

  const target = next.data ?? null
  const counting = autoplay && !cancelled && target !== null
  const [seconds, setSeconds] = useState(AUTOPLAY_SECONDS)

  const start = useCallback(
    (episode: NextUpEpisode) => {
      // The countdown, a click on Play now and a second `ended` can all arrive; the episode starts once.
      if (started.current) return
      started.current = true
      onPlayNext(episode)
    },
    [onPlayNext],
  )

  useEffect(() => {
    if (!counting || !target) return
    if (seconds <= 0) {
      start(target)
      return
    }
    const timer = window.setTimeout(() => setSeconds((value) => value - 1), 1_000)
    return () => window.clearTimeout(timer)
  }, [counting, seconds, start, target])

  const cancel = useCallback(() => {
    cancelledAutoplay.add(assetId)
    setCancelled(true)
  }, [assetId])

  useEffect(() => {
    if (!counting) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return
      event.preventDefault()
      cancel()
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [counting, cancel])

  const primary = useRef<HTMLButtonElement>(null)
  const ready = !next.isPending && !next.isError
  useEffect(() => {
    if (ready) primary.current?.focus()
  }, [ready, counting, cancelled])

  return (
    <div className="absolute inset-0 z-30 flex items-center justify-center bg-black/80 p-4">
      <section
        aria-label="End of playback"
        className="w-full max-w-md rounded-panel border border-line bg-surface p-5 text-center shadow-[var(--shadow-lift)]"
      >
        {next.isPending ? (
          <div role="status" className="flex flex-col items-center gap-3 py-4">
            <Spinner className="size-8" />
            <p className="text-sm text-muted">Looking for the next episode</p>
          </div>
        ) : next.isError ? (
          <div className="space-y-3">
            <h2 className="text-card font-semibold">Finished{title ? ` · ${title}` : ''}</h2>
            <p role="alert" className="text-sm text-danger">
              {errorMessage(next.error, 'The next episode could not be looked up.')}
            </p>
            <div className="flex flex-wrap justify-center gap-2">
              <Button ref={primary} onClick={() => void next.refetch()}>
                Try again
              </Button>
              <Button variant="subtle" onClick={onReplay}>
                Watch again
              </Button>
            </div>
            <BackLink to={backHref}>{backLabel}</BackLink>
          </div>
        ) : target ? (
          <div className="space-y-3">
            <p className="text-label uppercase text-faint">Up next</p>
            <h2 className="text-card font-semibold">
              {formatEpisodeCode(target.seasonNumber, target.episodeNumber)}
              {target.episodeTitle ? ` · ${target.episodeTitle}` : ''}
            </h2>
            {counting ? (
              <>
                <p aria-hidden="true" className="text-sm tabular-nums text-muted">
                  Starts in {seconds} s
                </p>
                <p className="sr-only" role="status">
                  The next episode starts in {AUTOPLAY_SECONDS} seconds. Press Escape to cancel.
                </p>
                <div className="flex flex-wrap justify-center gap-2">
                  <Button ref={primary} onClick={() => start(target)}>
                    Play now
                  </Button>
                  <Button variant="subtle" onClick={cancel}>
                    Cancel
                  </Button>
                </div>
              </>
            ) : (
              <>
                {cancelled && autoplay && <p className="text-sm text-muted">Automatic start cancelled.</p>}
                <div className="flex flex-wrap justify-center gap-2">
                  <Button ref={primary} onClick={() => start(target)}>
                    Play next episode
                  </Button>
                  <Button variant="subtle" onClick={onReplay}>
                    Watch again
                  </Button>
                </div>
              </>
            )}
            <BackLink to={backHref}>{backLabel}</BackLink>
          </div>
        ) : (
          <div className="space-y-3">
            <h2 className="text-card font-semibold">{title ? `You finished ${title}` : 'You finished this title'}</h2>
            <p className="text-sm text-muted">There is nothing after this to play right now.</p>
            <div className="flex flex-wrap justify-center gap-2">
              <Button ref={primary} onClick={onReplay}>
                Play again
              </Button>
            </div>
            <BackLink to={backHref}>{backLabel}</BackLink>
          </div>
        )}
      </section>
    </div>
  )
}

function BackLink({ to, children }: { to: string; children: string }) {
  return (
    <Link to={to} className="inline-block text-sm text-muted underline-offset-4 hover:text-fg hover:underline">
      {children}
    </Link>
  )
}
