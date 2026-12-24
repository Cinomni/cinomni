import { useState } from 'react'
import { useNavigate } from 'react-router'
import type { Episode, MediaAssetSummary, MonitoredTarget, PlaybackProgressView } from '@/api/types'
import { InteractiveSearchDialog } from '@/features/search/InteractiveSearchDialog'
import { errorMessage } from '@/lib/api'
import { cn } from '@/lib/cn'
import { formatAirDate, formatEpisodeCode, isUnaired } from '@/lib/format'
import { MediaStatus } from '@/components/media/MediaStatus'
import { startOverPath } from '@/components/media/primaryAction'
import { useSetWatched, watchedMenuItem } from '@/features/viewing/useWatched'
import { episodeAvailabilityLabel, mediaStateFromEpisode, type EpisodeAvailability } from '@/lib/status'
import { CheckIcon, EyeIcon, EyeOffIcon, PlayIcon, SearchIcon } from '@/ui/icons'
import { Menu, type MenuItem } from '@/ui/Menu'
import { Switch } from '@/ui/Switch'
import { useSetEpisodeMonitored } from './useSeries'

/** What the row reports about the episode: on disk, gone from it, wanted but absent, or not broadcast yet. */
export function availabilityOfEpisode(episode: Episode): EpisodeAvailability {
  if (episode.hasAsset) return 'InLibrary'
  if (episode.fileMissing) return 'FileMissing'
  return isUnaired(episode.airDate, episode.airDateTime) ? 'Unaired' : 'Missing'
}

/**
 * One episode of a season: its code, title and air date, whether it is in the library, and — for an
 * administrator — a monitoring toggle. Everyone else sees the state without a control the API would
 * refuse them. Every viewer, though, can mark an episode they have a file for as watched or not, and start
 * it over.
 */
export function EpisodeRow({
  workId,
  episode,
  target,
  asset,
  progress,
  canManage,
}: {
  workId: string
  episode: Episode
  target: MonitoredTarget | null
  asset?: MediaAssetSummary
  /** Where this viewer stands in the episode's file, when they have started or finished it. */
  progress?: PlaybackProgressView | null
  canManage: boolean
}) {
  const navigate = useNavigate()
  const [searching, setSearching] = useState(false)
  const setMonitored = useSetEpisodeMonitored(workId, episode.seasonNumber)
  const setWatched = useSetWatched()
  const watched = progress?.played ?? false
  const fraction =
    progress?.resumable && progress.durationTicks > 0
      ? Math.min(1, progress.positionTicks / progress.durationTicks)
      : null

  // The library knows this file, and the disk no longer has it: nothing to play, and not the same
  // thing as an episode that was never obtained. Its file, where the row has one, is the closest word on it.
  const availability = asset?.state === 'Missing' ? 'FileMissing' : availabilityOfEpisode(episode)
  const fileMissing = availability === 'FileMissing'
  const playable = asset?.state === 'Active'
  const code = formatEpisodeCode(episode.seasonNumber, episode.number)
  const airDate = formatAirDate(episode.airDate)

  const menuItems: MenuItem[] = [
    ...(asset
      ? [
          watchedMenuItem({
            played: watched,
            icon: watched ? <EyeOffIcon /> : <EyeIcon />,
            disabled: setWatched.isPending,
            onSelect: (played) => setWatched.mutate({ assetIds: [asset.id], played }),
          }),
          ...(playable && progress?.resumable
            ? [
                {
                  label: 'Start from the beginning',
                  icon: <PlayIcon />,
                  onSelect: () => void navigate(startOverPath(asset.id)),
                },
              ]
            : []),
        ]
      : []),
    ...(canManage && target
      ? [{ label: 'Find releases', icon: <SearchIcon />, onSelect: () => setSearching(true) }]
      : []),
  ]

  return (
    <li className="group/row -mx-3 flex items-center gap-3 rounded-control px-3 py-2 transition-colors hover:bg-surface sm:gap-4">
      {/* Play leads the row: it is the one action everyone has, and it sits where the eye starts. */}
      {playable ? (
        <button
          onClick={() => navigate(`/watch/${asset.id}`)}
          aria-label={`Play ${code}${watched ? ' again' : ''}`}
          className="grid size-9 shrink-0 place-items-center rounded-full bg-elevated text-fg transition-colors hover:bg-accent hover:text-on-accent"
        >
          <PlayIcon className="ml-0.5 size-4" />
        </button>
      ) : (
        <span aria-hidden="true" className="size-9 shrink-0" />
      )}

      <span className="w-14 shrink-0 font-mono text-meta text-faint">{code}</span>

      <div className="min-w-0 flex-1">
        <p className={cn('truncate text-card', watched ? 'text-muted' : 'text-fg')}>
          {episode.title ?? 'Untitled episode'}
          {watched && (
            <>
              <CheckIcon className="ml-1.5 inline size-3.5 text-success" />
              <span className="sr-only"> — watched</span>
            </>
          )}
        </p>
        {airDate && <p className="mt-0.5 text-meta tabular-nums text-faint">{airDate}</p>}
        {fraction !== null && (
          <span
            role="progressbar"
            aria-label={`${code} progress`}
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={Math.round(fraction * 100)}
            className="mt-1 block h-0.75 w-24 overflow-hidden rounded-full bg-line"
          >
            <span className="block h-full rounded-full bg-accent" style={{ width: `${fraction * 100}%` }} />
          </span>
        )}
        {setWatched.isError && (
          <p role="alert" className="mt-0.5 text-meta text-danger">
            {errorMessage(setWatched.error, `${code} could not be marked.`)}
          </p>
        )}
        {fileMissing && (
          <p className="mt-0.5 text-meta text-muted">
            The file is no longer on the disk. It plays again once it is put back and its folder is scanned.
          </p>
        )}
      </div>

      <MediaStatus
        state={mediaStateFromEpisode[availability]}
        label={episodeAvailabilityLabel[availability]}
        className="shrink-0"
      />

      {canManage && target && (
        <Switch
          checked={target.monitored}
          disabled={setMonitored.isPending}
          label={`Monitor ${code}`}
          onChange={(monitored) => setMonitored.mutate({ targetId: target.id, monitored })}
        />
      )}
      {menuItems.length > 0 && <Menu label={`Actions for ${code}`} size="icon-sm" items={menuItems} />}
      {canManage && target && (
        <>
          <InteractiveSearchDialog
            targetId={target.id}
            title={code}
            open={searching}
            onClose={() => setSearching(false)}
          />
        </>
      )}
    </li>
  )
}
