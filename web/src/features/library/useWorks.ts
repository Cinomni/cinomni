import { useQuery } from '@tanstack/react-query'
import { catalogApi } from '@/api/endpoints'
import { useByIds } from '@/lib/useByIds'

/** Enough to fill two screen widths of a rail; the library page is where the rest lives. */
export const RECENT_LIMIT = 20

/** The newest titles and the one Home opens on. Home and the empty search field share this one read. */
export function useRecentWorks() {
  return useQuery({
    queryKey: ['works', 'recent'],
    queryFn: ({ signal }) => catalogApi.recent(RECENT_LIMIT, signal),
  })
}

/** The titles a page names without listing them. One hidden from this account is not found, like one that is gone. */
export function useWorksById(ids: readonly string[]) {
  return useByIds(['works', 'by-ids'], ids, catalogApi.byIds)
}
