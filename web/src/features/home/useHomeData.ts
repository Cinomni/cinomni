import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { catalogApi, monitoringApi, playbackApi } from '@/api/endpoints'
import type { ContinueWatchingItem, ContinueWatchingWork, Work } from '@/api/types'
import { RECENT_LIMIT, useRecentWorks, useWorksById } from '@/features/library/useWorks'

/** How many tiles the rail asks for; the server answers one per title and caps it at 24. */
export const CONTINUE_LIMIT = 24
const UPCOMING_LIMIT = 12

export interface ContinueItem {
  work: ContinueWatchingWork & { id: string }
  assetId: string
  positionTicks: number
  /** 0 when the player never reported a runtime; then only the position can be shown. */
  durationTicks: number
  /** A series whose last episode was finished, offered with its next one; nothing of it is started. */
  isNextUp: boolean
  /** Set for a series: the episode this tile plays. */
  seasonNumber: number | null
  episodeNumber: number | null
  episodeTitle: string | null
}

/**
 * What the viewer can carry on with, one tile per title. The server already chose and ordered the rows (a
 * title part way through, or the next episode of a series just finished, visible to this viewer, most
 * recent first) and named the title of each.
 */
export function continueWatching(items: readonly ContinueWatchingItem[]): ContinueItem[] {
  const seen = new Set<string>()
  const tiles: ContinueItem[] = []
  for (const row of items) {
    if (seen.has(row.workId)) continue
    seen.add(row.workId)
    tiles.push({
      work: { ...row.work, id: row.workId },
      assetId: row.assetId,
      positionTicks: row.positionTicks,
      durationTicks: row.durationTicks,
      isNextUp: row.isNextUp,
      seasonNumber: row.seasonNumber,
      episodeNumber: row.episodeNumber,
      episodeTitle: row.episodeTitle,
    })
  }
  return tiles
}

/** How far through the item the viewer is, 0..1, or null when the runtime is unknown. */
export function progressFraction(item: Pick<ContinueItem, 'positionTicks' | 'durationTicks'>): number | null {
  return item.durationTicks > 0 ? Math.min(1, item.positionTicks / item.durationTicks) : null
}

export function useHomeData(isAdmin: boolean) {
  const recent = useRecentWorks()

  const progress = useQuery({
    queryKey: ['playback', 'continue'],
    queryFn: ({ signal }) => playbackApi.continueWatching(CONTINUE_LIMIT, signal),
  })
  const continueItems = useMemo(() => continueWatching(progress.data ?? []), [progress.data])

  // Under the calendar page's key, so whatever makes that page stale re-reads this rail too.
  const calendar = useQuery({
    queryKey: ['monitoring', 'calendar', { limit: UPCOMING_LIMIT }],
    queryFn: () => monitoringApi.calendar(UPCOMING_LIMIT),
  })

  return { recent, progress, calendar, trending: useTrending(isAdmin), continueItems }
}

/** The titles of the import lists that are in the library, in the lists' own order. */
function useTrending(isAdmin: boolean): Work[] {
  // Administrator-only on the API; a member's client never asks. Same key as the console page.
  const importList = useQuery({
    queryKey: ['catalog', 'import-list'],
    queryFn: catalogApi.importList,
    enabled: isAdmin,
  })
  const ids = [
    ...new Set((importList.data?.entries ?? []).map((entry) => entry.workId).filter((id): id is string => id !== null)),
  ]
  const works = useWorksById(ids)
  return ids
    .map((id) => works.find(id))
    .filter((work): work is Work => work !== undefined)
    .slice(0, RECENT_LIMIT)
}
