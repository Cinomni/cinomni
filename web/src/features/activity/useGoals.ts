import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { acquisitionApi } from '@/api/endpoints'
import type { AcquisitionIntentSummary, IntentState } from '@/api/types'
import { useByIds } from '@/lib/useByIds'
import { useFallbackRefetchInterval } from '@/realtime/useRealtimeStatus'

/** Goals per request. There is one for everything the library ever acquired, so no page asks for them all. */
const GOAL_PAGE_SIZE = 50

export type GoalGroup = 'attention' | 'progress' | 'done'

/** Which heading a goal sits under. Failure first: it is the only group that needs a person. */
const GROUP_OF: Record<IntentState, GoalGroup> = {
  Exhausted: 'attention',
  Requested: 'progress',
  Planned: 'progress',
  Searching: 'progress',
  CandidateSelected: 'progress',
  Downloading: 'progress',
  Importing: 'progress',
  Available: 'done',
  Cancelled: 'done',
}

const STATES = Object.keys(GROUP_OF) as IntentState[]

export interface GoalList {
  rows: AcquisitionIntentSummary[]
  /** How many there are in all, loaded or not. */
  total: number
  hasOlder: boolean
  isLoadingOlder: boolean
  isOlderError: boolean
  loadOlder: () => void
}

function useGoalPages(group: GoalGroup, refetchInterval: number | false) {
  return useInfiniteQuery({
    queryKey: ['intents', 'page', group],
    queryFn: ({ pageParam, signal }) =>
      acquisitionApi.intentsPage(STATES.filter((state) => GROUP_OF[state] === group), pageParam, GOAL_PAGE_SIZE, signal),
    initialPageParam: 0,
    getNextPageParam: (last) => {
      const next = last.offset + last.items.length
      return last.items.length > 0 && next < last.total ? next : undefined
    },
    refetchInterval,
  })
}

type GoalPages = ReturnType<typeof useGoalPages>

/**
 * The goals of the activity page, a page of each group at a time, plus the ones in `named`: a transfer or a
 * waiting release belongs under its goal even when that goal is older than what is loaded.
 */
export function useGoals(named: readonly string[]) {
  // Every acquisition step announces itself on the live stream; the interval is the fallback for when
  // that stream is not up.
  const refetchInterval = useFallbackRefetchInterval(4_000)
  const attention = useGoalPages('attention', refetchInterval)
  const progress = useGoalPages('progress', refetchInterval)
  const done = useGoalPages('done', refetchInterval)
  const all = [attention, progress, done]
  const isReady = all.every((pages) => pages.data !== undefined)

  const paged = useMemo(() => {
    const goals = new Map<string, AcquisitionIntentSummary>()
    for (const data of [attention.data, progress.data, done.data]) {
      for (const goal of data?.pages.flatMap((page) => page.items) ?? []) goals.set(goal.id, goal)
    }
    return goals
  }, [attention.data, progress.data, done.data])
  const older = isReady ? [...new Set(named)].filter((id) => !paged.has(id)) : []
  const others = useByIds(['intents', 'by-ids'], older, acquisitionApi.intentsByIds, refetchInterval)
  const otherGoals = older.map((id) => others.find(id)).filter((goal) => goal !== undefined)

  // An older page that failed to load says so under its group; anything else that failed is the page's.
  const failed = all.find((pages) => pages.isError && !pages.isFetchNextPageError)

  return {
    groups: {
      attention: listOf(attention, 'attention', paged, otherGoals),
      progress: listOf(progress, 'progress', paged, otherGoals),
      done: listOf(done, 'done', paged, otherGoals),
    },
    isPending: !isReady && !failed,
    isError: failed !== undefined,
    error: failed?.error ?? null,
    refetch: () => all.filter((pages) => pages.isError).forEach((pages) => void pages.refetch()),
    /** False only when the server was asked and there is no such goal, or could not say. */
    mayExist: (id: string) => paged.has(id) || others.find(id) !== undefined || !isReady || others.isLoading,
  }
}

function listOf(
  pages: GoalPages,
  group: GoalGroup,
  paged: ReadonlyMap<string, AcquisitionIntentSummary>,
  others: readonly AcquisitionIntentSummary[],
): GoalList {
  // A goal that moved on while the groups were read can be in two of them; it is shown where it is now.
  const rows = [...paged.values(), ...others].filter((goal) => GROUP_OF[goal.state] === group)
  return {
    rows,
    total: Math.max(pages.data?.pages.at(-1)?.total ?? 0, rows.length),
    hasOlder: pages.hasNextPage,
    isLoadingOlder: pages.isFetchingNextPage,
    isOlderError: pages.isFetchNextPageError,
    loadOlder: () => void pages.fetchNextPage(),
  }
}
