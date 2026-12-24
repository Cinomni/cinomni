import { useQueries, useQueryClient, type QueryClient } from '@tanstack/react-query'

/** How many ids one request asks about: a page of rows, and a URL no proxy finds too long. */
const CHUNK = 60

interface Row {
  id: string
}

export interface RowsById<T> {
  find: (id: string) => T | undefined
  /** Whether an answer is still on the way, so a row not found yet may only be late. */
  isLoading: boolean
  isError: boolean
  error: unknown
  refetch: () => void
}

/**
 * The rows with these ids, for a page that lists something else and has to name them: a few bounded requests
 * for what is on screen, instead of the whole list they come from. An id that does not exist, or that this
 * account may not see, is simply not found.
 *
 * `key` has to begin with the key that makes such rows stale. When the ids change, the rows already read keep
 * showing until the answer for the new ids is in.
 */
export function useByIds<T extends Row>(
  key: readonly string[],
  ids: readonly string[],
  read: (ids: readonly string[], signal: AbortSignal) => Promise<T[]>,
  refetchInterval: number | false = false,
): RowsById<T> {
  const queryClient = useQueryClient()
  return useQueries({
    queries: chunksOf(ids).map((chunk) => ({
      queryKey: [...key, chunk.join(',')],
      queryFn: ({ signal }: { signal: AbortSignal }) => read(chunk, signal),
      placeholderData: () => alreadyRead<T>(queryClient, key, chunk),
      refetchInterval,
    })),
    combine: (results) => {
      const rows = new Map(results.flatMap((result) => (result.data ?? []).map((row) => [row.id, row] as const)))
      return {
        find: (id: string) => rows.get(id),
        isLoading: results.some((result) => result.isPending || result.isPlaceholderData),
        isError: results.some((result) => result.isError),
        error: results.find((result) => result.isError)?.error ?? null,
        refetch: () => results.forEach((result) => void result.refetch()),
      }
    },
  })
}

/** Sorted, so the same ids in another order are the same question. */
function chunksOf(ids: readonly string[]): string[][] {
  const unique = [...new Set(ids)].sort()
  const chunks: string[][] = []
  for (let i = 0; i < unique.length; i += CHUNK) chunks.push(unique.slice(i, i + CHUNK))
  return chunks
}

/** Those of the ids that another set of ids already brought. */
function alreadyRead<T extends Row>(client: QueryClient, key: readonly string[], ids: readonly string[]): T[] | undefined {
  const wanted = new Set(ids)
  const rows = new Map<string, T>()
  for (const [, data] of client.getQueriesData<T[]>({ queryKey: key })) {
    for (const row of data ?? []) if (wanted.has(row.id)) rows.set(row.id, row)
  }
  return rows.size > 0 ? [...rows.values()] : undefined
}
