import { useMutation, useQueryClient, type Query, type QueryKey } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { PlaybackProgressView } from '@/api/types'
import type { MenuItem } from '@/ui/Menu'

/** The server takes at most this many files in one call; a season of a long show can hold more. */
const BATCH = 200

/** The view a file has once the viewer marked it: finished, or not started and with no position to resume. */
function marked(
  assetId: string,
  played: boolean,
  before: PlaybackProgressView | null | undefined,
): PlaybackProgressView {
  return {
    assetId,
    positionTicks: played ? (before?.positionTicks ?? 0) : 0,
    played,
    playCount: before?.playCount ?? 0,
    unitId: before?.unitId ?? null,
    durationTicks: before?.durationTicks ?? 0,
    workId: before?.workId ?? null,
    updatedAt: before?.updatedAt ?? null,
    resumable: false,
    finishedAt: before?.finishedAt ?? null,
  }
}

type Snapshot = [QueryKey, unknown][]

const isSeasonProgress = (query: Query) => query.queryKey[0] === 'series' && query.queryKey[4] === 'progress'

/**
 * Marks files watched or not for the signed-in viewer — a film, an episode, a whole season. The marks show
 * at once in every list already on screen and are put back if the server refuses; afterwards everything
 * that depends on them (continue watching, next up, history, the series page) is read again.
 */
export function useSetWatched() {
  const queryClient = useQueryClient()

  return useMutation({
    mutationFn: async ({ assetIds, played }: { assetIds: readonly string[]; played: boolean }) => {
      if (assetIds.length === 1) return [await playbackApi.setWatched(assetIds[0] as string, played)]
      const changed: PlaybackProgressView[] = []
      for (let i = 0; i < assetIds.length; i += BATCH) {
        changed.push(...(await playbackApi.setWatchedMany(assetIds.slice(i, i + BATCH), played)))
      }
      return changed
    },
    onMutate: async ({ assetIds, played }) => {
      const ids = new Set(assetIds)
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['playback', 'progress'] }),
        queryClient.cancelQueries({ predicate: isSeasonProgress }),
      ])
      const previous: Snapshot = []

      for (const assetId of assetIds) {
        const key = ['playback', 'progress', assetId]
        previous.push([key, queryClient.getQueryData(key)])
        queryClient.setQueryData<PlaybackProgressView | null>(key, (before) => marked(assetId, played, before))
      }
      for (const [key, data] of queryClient.getQueriesData<ReadonlyMap<string, PlaybackProgressView>>({
        predicate: isSeasonProgress,
      })) {
        if (!data) continue
        previous.push([key, data])
        const next = new Map(data)
        for (const assetId of ids) {
          // A season's flags only list files it asked about; a file it did not ask about stays out.
          if (data.has(assetId) || played) next.set(assetId, marked(assetId, played, data.get(assetId)))
        }
        queryClient.setQueryData(key, next)
      }
      return { previous }
    },
    onError: (_error, _variables, context) => {
      for (const [key, data] of context?.previous ?? []) queryClient.setQueryData(key, data)
    },
    onSettled: () =>
      Promise.all(
        [
          ['playback', 'progress'],
          ['playback', 'in-progress'],
          ['playback', 'continue'],
          ['playback', 'history'],
          ['playback', 'watch-states'],
          ['series'],
        ].map((queryKey) => queryClient.invalidateQueries({ queryKey })),
      ),
  })
}

/** The menu entry that flips a title's watched mark: "Mark as watched" until it is, then the reverse. */
export function watchedMenuItem({
  played,
  disabled,
  onSelect,
  icon,
}: {
  played: boolean
  disabled?: boolean
  onSelect: (played: boolean) => void
  icon?: MenuItem['icon']
}): MenuItem {
  return {
    label: played ? 'Mark as unwatched' : 'Mark as watched',
    icon,
    disabled,
    onSelect: () => onSelect(!played),
  }
}
