import { useMemo } from 'react'
import { useQueries } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { Work } from '@/api/types'

/** One request asks about this many films: a library page, so the question stays as small as the screen. */
const CHUNK = 60

export interface WatchBadge {
  played: boolean
  /** 0..1 through the film when part way, else undefined. */
  fraction: number | undefined
}

/**
 * Where the viewer stands on the films on screen, for the tick and the progress edge on their posters:
 * one bounded request per page of the grid, not one per card. Series carry no mark of their own — which
 * episode they are at is the series page's business.
 */
export function useWatchStates(works: readonly Work[]): ReadonlyMap<string, WatchBadge> {
  const chunks = useMemo(() => {
    const ids = works.filter((work) => work.kind === 'Movie' && work.hasAsset).map((work) => work.id)
    const groups: string[][] = []
    for (let i = 0; i < ids.length; i += CHUNK) groups.push(ids.slice(i, i + CHUNK))
    return groups
  }, [works])

  return useQueries({
    queries: chunks.map((ids) => ({
      queryKey: ['playback', 'watch-states', ids.join(',')],
      queryFn: ({ signal }: { signal: AbortSignal }) => playbackApi.watchStates(ids, signal),
      staleTime: 30_000,
      // A badge is an extra: a failed read leaves the posters as they were, with no message of its own.
      retry: false,
    })),
    combine: (results) => {
      const badges = new Map<string, WatchBadge>()
      for (const result of results) {
        for (const state of result.data ?? []) {
          badges.set(state.workId, {
            played: state.played,
            fraction:
              state.resumable && state.durationTicks > 0
                ? Math.min(1, state.positionTicks / state.durationTicks)
                : undefined,
          })
        }
      }
      return badges
    },
  })
}
