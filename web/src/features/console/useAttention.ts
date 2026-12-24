import { useQuery } from '@tanstack/react-query'
import { operationsApi } from '@/api/endpoints'

/** The key every reader of the attention list shares, so the badge and the panel are one request. */
export const attentionQueryKey = ['attention'] as const

/**
 * What needs a person right now. Nothing pushes some of these (a download that stops moving raises no
 * event), so the list is asked for on a slow timer as well as whenever the live stream says a goal or a
 * notice changed. Only an administrator may read it: pass `enabled` false for anybody else.
 */
export function useAttention(enabled: boolean) {
  return useQuery({
    queryKey: attentionQueryKey,
    queryFn: operationsApi.attention,
    enabled,
    refetchInterval: 60_000,
  })
}
