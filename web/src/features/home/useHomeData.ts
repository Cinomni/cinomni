import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { catalogApi, libraryApi, monitoringApi, playbackApi } from '@/api/endpoints'
import type { ContinueWatchingItem, Work } from '@/api/types'

/** How many tiles the rail asks for; the server answers one per title and caps it at 24. */
export const CONTINUE_LIMIT = 24

export interface ContinueItem {
  work: Work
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

/** Newest first. Work ids are UUIDv7, so their string order is creation order. */
export function newestFirst(works: readonly Work[]): Work[] {
  return [...works].sort((a, b) => b.id.localeCompare(a.id))
}

/**
 * What the viewer can carry on with, one tile per title. The server already chose and ordered the rows (a
 * title part way through, or the next episode of a series just finished, visible to this viewer, most
 * recent first); this only pairs each with its work.
 */
export function continueWatching(works: readonly Work[], items: readonly ContinueWatchingItem[]): ContinueItem[] {
  const workById = new Map(works.map((work) => [work.id, work]))
  const seen = new Set<string>()
  const tiles: ContinueItem[] = []
  for (const row of items) {
    const work = workById.get(row.workId)
    if (!work || seen.has(work.id)) continue
    seen.add(work.id)
    tiles.push({
      work,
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

/**
 * The title the home page opens on: the newest one that can be watched right now and has a backdrop to
 * show, then the newest with a backdrop at all, then simply the newest. A presentation choice over the
 * catalog's own answer — nothing here ranks or recommends.
 */
export function pickFeatured(works: readonly Work[]): Work | null {
  const newest = newestFirst(works)
  const watchable = (work: Work) => work.hasAsset || work.availableEpisodeCount > 0
  return (
    newest.find((work) => work.backdropUrl && watchable(work)) ??
    newest.find((work) => work.backdropUrl) ??
    newest[0] ??
    null
  )
}

export function useHomeData(isAdmin: boolean) {
  // Same key as the activity page and the search overlay: one read of the visible catalog.
  const works = useQuery({ queryKey: ['works', null], queryFn: () => catalogApi.list() })
  const assets = useQuery({ queryKey: ['assets', 'all'], queryFn: () => libraryApi.assets() })

  const progress = useQuery({
    queryKey: ['playback', 'continue'],
    queryFn: ({ signal }) => playbackApi.continueWatching(CONTINUE_LIMIT, signal),
  })

  // Same key as the calendar page.
  const calendar = useQuery({ queryKey: ['monitoring', 'calendar'], queryFn: () => monitoringApi.calendar() })

  // Administrator-only on the API; a member's client never asks. Same key as the console page.
  const importList = useQuery({
    queryKey: ['catalog', 'import-list'],
    queryFn: catalogApi.importList,
    enabled: isAdmin,
  })

  const continueItems = useMemo(
    () => continueWatching(works.data ?? [], progress.data ?? []),
    [works.data, progress.data],
  )

  return { works, assets, progress, calendar, importList, continueItems }
}
