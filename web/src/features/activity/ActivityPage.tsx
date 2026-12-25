import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from 'react-router'
import { downloadsApi, monitoringApi } from '@/api/endpoints'
import type {
  AcquisitionIntentSummary,
  DownloadTaskSummary,
  MonitoredTarget,
  TunnelEgressStatus,
  WaitingDownload,
  Work,
} from '@/api/types'
import { PageHeader } from '@/components/PageHeader'
import { PosterArt } from '@/components/media/MediaPoster'
import { PipelineSteps } from '@/components/media/PipelineSteps'
import { Badge } from '@/ui/Badge'
import { TransferPanel } from '@/features/downloads/TransferPanel'
import { useWorksById } from '@/features/library/useWorks'
import { errorMessage } from '@/lib/api'
import { formatEpisodeCode, formatRelative } from '@/lib/format'
import { failureClassLabel, failureClassTone, failureText, formatDue } from '@/lib/recovery'
import { workPath } from '@/lib/routes'
import { intentLabel, intentPipeline } from '@/lib/status'
import { useByIds } from '@/lib/useByIds'
import { useFallbackRefetchInterval } from '@/realtime/useRealtimeStatus'
import { Alert } from '@/ui/Alert'
import { Button, ButtonLink } from '@/ui/Button'
import { ActivityIcon } from '@/ui/icons'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { Skeleton } from '@/ui/Skeleton'
import { GoalStatus } from './GoalStatus'
import { IntentDetail } from './IntentDetail'
import { useGoals, type GoalGroup } from './useGoals'

const GROUPS: readonly { key: GoalGroup; title: string; description: string }[] = [
  {
    key: 'attention',
    title: 'Needs attention',
    description:
      'These gave up, or used every attempt without an acceptable release, and are not searched again until somebody retries. Open one to see why, retry it, or search yourself.',
  },
  { key: 'progress', title: 'In progress', description: 'Searching, downloading or importing right now.' },
  { key: 'done', title: 'Done', description: 'Reached the library.' },
]

export function ActivityPage() {
  // The torrents behind those titles. Their figures arrive on the live stream, which writes straight
  // into this cache entry; the interval is only what happens when that stream is down. A failure here
  // costs the figures, never the titles — the page still says where every goal stands.
  const transfers = useQuery({
    queryKey: ['downloads'],
    queryFn: downloadsApi.list,
    refetchInterval: useFallbackRefetchInterval(3_000),
  })
  // Needed to know whether a network-held task may be resumed with an override: PauseAndAlert allows
  // one, Block never does. Unknown means no override is offered.
  const tunnel = useQuery({
    queryKey: ['downloads', 'tunnel'],
    queryFn: downloadsApi.tunnel,
    refetchInterval: useFallbackRefetchInterval(15_000),
  })

  // Releases that were chosen and are not a download yet because the engine, the indexer, the tunnel or
  // the disk is in the way. They have no transfer to show, so without this list they would look lost.
  const waiting = useQuery({
    queryKey: ['downloads', 'waiting'],
    queryFn: downloadsApi.waiting,
    refetchInterval: useFallbackRefetchInterval(5_000),
  })

  // A transfer or a wait belongs under its goal, so the goals they name are read even when they are older
  // than the pages shown.
  const goals = useGoals([
    ...(transfers.data ?? []).flatMap((task) => task.intentIds),
    ...(waiting.data ?? []).map((row) => row.intentId),
  ])
  const waitingByIntent = new Map((waiting.data ?? []).map((row) => [row.intentId, row]))
  // Only one whose goal is gone needs a place of its own, so it is not lost.
  const waitingRows = (waiting.data ?? []).filter((row) => !goals.mayExist(row.intentId))

  // Which torrents each goal is waiting on. A season pack serves several goals, so it appears under
  // each of them; a torrent no goal claims still has to be reachable, so it is kept aside.
  const transfersByIntent = useMemo(() => {
    const byIntent = new Map<string, DownloadTaskSummary[]>()
    for (const task of transfers.data ?? []) {
      for (const intentId of task.intentIds) {
        byIntent.set(intentId, [...(byIntent.get(intentId) ?? []), task])
      }
    }
    return byIntent
  }, [transfers.data])
  const unclaimed = (transfers.data ?? []).filter((task) => !task.intentIds.some(goals.mayExist))

  const listed = GROUPS.flatMap((group) => goals.groups[group.key].rows)
  // What each row is about: its title, and for a series which episode or season, since a page of rows that
  // all read "Severance" says nothing. The second is an enrichment only — without it a row still names its
  // title and state.
  const works = useWorksById([...listed, ...waitingRows].map((row) => row.workId))
  const targets = useByIds(
    ['monitoring', 'targets', 'by-ids'],
    listed.map((intent) => intent.targetId),
    monitoringApi.targetsByIds,
  )
  const titleOf = (workId: string) => works.find(workId)?.title ?? (works.isLoading ? 'Loading title' : 'Unknown title')

  const [selectedIntent, setSelectedIntent] = useState<AcquisitionIntentSummary | null>(null)

  return (
    <>
      <PageHeader
        title="Activity"
        subtitle="Every monitored title on its way to your library, with its transfer as it happens."
      />

      {transfers.isError && (
        <Alert tone="warning" className="mb-6">
          {errorMessage(transfers.error, 'Live transfer figures could not be read.')} Titles below still show
          where each one stands.
        </Alert>
      )}

      {waiting.isError && (
        <Alert tone="warning" className="mb-6">
          {errorMessage(waiting.error, 'What is waiting to start could not be read.')}
        </Alert>
      )}

      {goals.isPending ? (
        <div role="status" aria-label="Loading activity" className="space-y-4">
          {Array.from({ length: 4 }, (_, index) => (
            <Skeleton key={index} className="h-16" />
          ))}
        </div>
      ) : goals.isError ? (
        <ErrorState title="Could not load activity" message={errorMessage(goals.error)} onRetry={goals.refetch} />
      ) : works.isError ? (
        // A goal only carries the id of its title; without the titles we cannot say which one it is about,
        // so this must not silently degrade into "Unknown title" rows.
        <ErrorState title="Could not load titles" message={errorMessage(works.error)} onRetry={works.refetch} />
      ) : listed.length === 0 && unclaimed.length === 0 && waitingRows.length === 0 ? (
        <EmptyState
          icon={<ActivityIcon className="size-9" />}
          title="Nothing in progress"
          description="When a monitored title starts searching, downloading or importing, it shows up here — with every step it takes on the way."
          action={
            <ButtonLink to="/console/wanted" variant="subtle">
              See what is wanted
            </ButtonLink>
          }
        />
      ) : (
        <div className="space-y-12">
          {GROUPS.map((group) => {
            const { rows, total, hasOlder, isLoadingOlder, isOlderError, loadOlder } = goals.groups[group.key]
            if (rows.length === 0) return null
            return (
              <section key={group.key} aria-labelledby={`activity-${group.key}`}>
                <div className="mb-2 flex items-baseline gap-3">
                  <h2 id={`activity-${group.key}`} className="text-section text-fg">
                    {group.title}
                  </h2>
                  <span className="text-meta tabular-nums text-faint">{total}</span>
                </div>
                <p className="mb-4 text-meta text-muted">{group.description}</p>
                <ul className="divide-y divide-line-soft">
                  {rows.map((intent) => (
                    <IntentRow
                      key={intent.id}
                      intent={intent}
                      work={works.find(intent.workId) ?? null}
                      name={titleOf(intent.workId)}
                      target={targets.find(intent.targetId)}
                      waiting={waitingByIntent.get(intent.id)}
                      transfers={transfersByIntent.get(intent.id) ?? []}
                      transfersKnown={transfers.isSuccess}
                      tunnel={tunnel.data}
                      onOpen={() => setSelectedIntent(intent)}
                    />
                  ))}
                </ul>
                {hasOlder && (
                  <div className="mt-6 flex justify-center">
                    <Button variant="subtle" loading={isLoadingOlder} onClick={loadOlder}>
                      Show older
                      <span className="sr-only"> under {group.title}</span>
                    </Button>
                  </div>
                )}
                {isOlderError && (
                  <Alert tone="danger" className="mt-4">
                    Older entries could not be loaded. Try again.
                  </Alert>
                )}
              </section>
            )
          })}

          {waitingRows.length > 0 && (
            <section aria-labelledby="activity-waiting">
              <div className="mb-2 flex items-baseline gap-3">
                <h2 id="activity-waiting" className="text-section text-fg">
                  Waiting to start
                </h2>
                <span className="text-meta tabular-nums text-faint">{waitingRows.length}</span>
              </div>
              <p className="mb-4 text-meta text-muted">
                A release was chosen but cannot be handed to the download client yet, and its goal is not listed above. Each one is tried again
                by itself, and nothing is set aside while the cause is outside the release.
              </p>
              <ul className="divide-y divide-line-soft">
                {waitingRows.map((row) => (
                  <li key={row.attemptId} className="space-y-1 py-4 text-meta">
                    <p className="text-card font-semibold text-fg">{titleOf(row.workId)}</p>
                    <p className="flex flex-wrap items-center gap-x-2 gap-y-1 text-fg">
                      <Badge tone={failureClassTone[row.failure.class]}>{failureClassLabel[row.failure.class]}</Badge>
                      <span className="min-w-0 break-words">{failureText(row.failure)}</span>
                    </p>
                    <p className="text-muted">
                      Waiting since {formatRelative(row.since)}, tried {row.tries} {row.tries === 1 ? 'time' : 'times'}.{' '}
                      {row.nextTryAt ? `Next try ${formatDue(row.nextTryAt)}.` : 'It is tried again soon.'}
                    </p>
                  </li>
                ))}
              </ul>
            </section>
          )}

          {unclaimed.length > 0 && (
            <section aria-labelledby="activity-other-transfers">
              <div className="mb-2 flex items-baseline gap-3">
                <h2 id="activity-other-transfers" className="text-section text-fg">
                  Other transfers
                </h2>
                <span className="text-meta tabular-nums text-faint">{unclaimed.length}</span>
              </div>
              <p className="mb-4 text-meta text-muted">
                Torrents in the download client that no title above is waiting on.
              </p>
              <ul className="divide-y divide-line-soft">
                {unclaimed.map((task) => (
                  <li key={task.id} className="py-4">
                    <TransferPanel task={task} tunnel={tunnel.data} variant="standalone" />
                  </li>
                ))}
              </ul>
            </section>
          )}
        </div>
      )}

      {selectedIntent && (
        <IntentDetail
          intentId={selectedIntent.id}
          title={[titleOf(selectedIntent.workId), unitLabel(targets.find(selectedIntent.targetId))]
            .filter(Boolean)
            .join(' ')}
          open
          onClose={() => setSelectedIntent(null)}
        />
      )}
    </>
  )
}

/** "S01E03 · In Perpetuity", "Season 2", or nothing for a movie. */
function unitLabel(target: MonitoredTarget | undefined): string | null {
  if (!target || target.seasonNumber == null) return null
  if (target.kind === 'Season') return target.seasonNumber === 0 ? 'Specials' : `Season ${target.seasonNumber}`
  const code = formatEpisodeCode(target.seasonNumber, target.episodeNumber)
  return target.title ? `${code} · ${target.title}` : code
}

function IntentRow({
  intent,
  work,
  name,
  target,
  waiting,
  transfers,
  transfersKnown,
  tunnel,
  onOpen,
}: {
  intent: AcquisitionIntentSummary
  work: Work | null
  /** The title's name, or what to say instead of it. */
  name: string
  target: MonitoredTarget | undefined
  /** Set while the chosen release cannot be handed to the download client yet. */
  waiting: WaitingDownload | undefined
  transfers: readonly DownloadTaskSummary[]
  /** Whether the transfer list was read; only then can "none" be stated rather than assumed. */
  transfersKnown: boolean
  tunnel: TunnelEgressStatus | undefined
  onOpen: () => void
}) {
  const unit = unitLabel(target)
  const title = unit ? `${name} ${unit}` : name
  // The goal says Downloading, yet the client holds nothing for it: the torrent was removed or lost.
  // Left silent, the row reads as a download that simply shows no figures.
  const isMissingTransfer = intent.state === 'Downloading' && transfersKnown && transfers.length === 0
  return (
    <li className="py-4">
      <IntentSummaryLine intent={intent} work={work} name={name} unit={unit} title={title} onOpen={onOpen} />
      {/* Why it is not further on and what it does next, indented to the text column past the poster. */}
      <div className="mt-3 sm:pl-15">
        <GoalStatus intent={intent} compact />
        {waiting && (
          <div className="mt-1 space-y-1 text-meta">
            <p className="flex flex-wrap items-center gap-x-2 gap-y-1 text-fg">
              <Badge tone={failureClassTone[waiting.failure.class]}>{failureClassLabel[waiting.failure.class]}</Badge>
              <span className="min-w-0 break-words">Not started: {failureText(waiting.failure)}</span>
            </p>
            <p className="text-muted">
              Waiting since {formatRelative(waiting.since)}, tried {waiting.tries} {waiting.tries === 1 ? 'time' : 'times'}.{' '}
              {waiting.nextTryAt ? `Next try ${formatDue(waiting.nextTryAt)}.` : 'It is tried again soon.'}
            </p>
          </div>
        )}
      </div>
      {isMissingTransfer && (
        <Alert tone="warning" className="mt-4 sm:ml-15">
          No torrent is running for this title in the download client, so there is nothing to show progress
          for. Open its attempts to see what happened to the last one.
        </Alert>
      )}
      {transfers.length > 0 && (
        // Indented to the text column, past the poster, so the torrent reads as belonging to this title.
        <ul aria-label={`Transfers for ${title}`} className="mt-4 space-y-4 sm:pl-15">
          {transfers.map((task) => (
            <li key={task.id} className="rounded-panel bg-surface p-3">
              <TransferPanel task={task} tunnel={tunnel} />
            </li>
          ))}
        </ul>
      )}
    </li>
  )
}

function IntentSummaryLine({
  intent,
  work,
  name,
  unit,
  title,
  onOpen,
}: {
  intent: AcquisitionIntentSummary
  work: Work | null
  name: string
  unit: string | null
  title: string
  onOpen: () => void
}) {
  return (
    <div className="flex flex-col gap-4 sm:flex-row sm:items-center sm:gap-6">
      <div className="flex min-w-0 flex-1 items-center gap-4">
        <span className="h-16 w-11 shrink-0 overflow-hidden rounded-media bg-elevated">
          {work && <PosterArt work={work} />}
        </span>
        <div className="min-w-0">
          <Link
            to={workPath(work ?? { id: intent.workId, kind: 'Movie' })}
            className="block truncate text-card font-semibold text-fg hover:text-accent-strong"
          >
            {name}
          </Link>
          {unit && <p className="truncate font-mono text-meta text-fg/80">{unit}</p>}
          <p className={intent.state === 'Exhausted' ? 'text-meta text-danger' : 'text-meta text-muted'}>
            {intentLabel[intent.state]}
          </p>
          <p className="text-meta tabular-nums text-faint">
            Attempt {intent.attemptCount} of {intent.maxAttempts}
            {intent.selectedReleaseGuid ? ' · release selected' : ''}
          </p>
        </div>
      </div>
      <PipelineSteps position={intentPipeline[intent.state]} className="sm:w-96" />
      <Button size="sm" variant="ghost" onClick={onOpen} className="self-start sm:self-center">
        Attempts
        <span className="sr-only"> for {title}</span>
      </Button>
    </div>
  )
}
