import { useQuery } from '@tanstack/react-query'
import { catalogApi, libraryApi } from '@/api/endpoints'
import { formatEpisodeCode } from '@/lib/format'
import { workPath } from '@/lib/routes'

/** What a file is called and the route back to its title: one lookup for the player's header and everything that names a stream. */
export function useTitleInfo(assetId: string) {
  return useQuery({
    queryKey: ['playback-title', assetId],
    queryFn: async () => {
      const asset = await libraryApi.asset(assetId)
      const work = await catalogApi.get(asset.asset.workId)
      // An episode file plays one or more units of a series; the first names the session. A
      // multi-episode file is deliberately labelled by the episode it starts at.
      const unitId = work.kind === 'Series' ? asset.unitIds[0] : undefined
      const path = workPath(work)
      const base = { workTitle: work.title, isSeries: work.kind === 'Series' }
      if (!unitId) return { ...base, label: work.title, path }
      const episode = await catalogApi.episode(work.id, unitId)
      return {
        ...base,
        label: `${work.title} · ${formatEpisodeCode(episode.seasonNumber, episode.number)}`,
        path,
      }
    },
    staleTime: Infinity,
  })
}
