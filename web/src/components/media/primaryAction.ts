import type { NextUpEpisode, PlaybackProgressView, Work } from '@/api/types'
import { formatDuration, formatEpisodeCode, ticksToSeconds } from '@/lib/format'
import { workPath } from '@/lib/routes'

export type PrimaryActionKind = 'resume' | 'play' | 'details'

export interface PrimaryAction {
  kind: PrimaryActionKind
  label: string
  href: string
  /** Set when the action resumes: the same file from the beginning instead. */
  startOverHref?: string
}

/** The start of a file, whatever the server has stored: the player reads `start=0` as that. */
export function startOverPath(assetId: string): string {
  return `/watch/${assetId}?start=0`
}

/** What a film's or an episode's page needs to know about where the viewer stands. */
export type ViewingState = Pick<PlaybackProgressView, 'played' | 'resumable' | 'positionTicks'>

/**
 * The one action a title's hero leads with, chosen from state the server already decided: where the
 * viewer stopped, which episode is next, whether a file exists. Resume beats play, play beats reading
 * about it. The label carries the specifics ("Resume · 42:10", "Play S02E03") so the button alone says
 * what will happen; a title the viewer has finished says "Play again", because it starts from the
 * beginning. Whether a position is worth resuming is the server's word (`resumable`), not a number here.
 */
export function primaryActionFor({
  work,
  playableAssetId,
  progress,
  nextUp,
}: {
  work: Pick<Work, 'id' | 'kind'>
  /** A movie's playable file, when there is one. */
  playableAssetId?: string | null
  /** Where the viewer stands in that file, if anywhere. */
  progress?: ViewingState | null
  /** A series' next episode for this viewer, as the playback module computed it. */
  nextUp?: NextUpEpisode | null
}): PrimaryAction {
  if (work.kind === 'Series' && nextUp) {
    const code = formatEpisodeCode(nextUp.seasonNumber, nextUp.episodeNumber)
    const href = `/watch/${nextUp.assetId}`
    return nextUp.resumePositionTicks > 0
      ? { kind: 'resume', label: `Resume ${code}`, href, startOverHref: startOverPath(nextUp.assetId) }
      : { kind: 'play', label: `Play ${code}`, href }
  }
  if (work.kind !== 'Series' && playableAssetId) {
    const href = `/watch/${playableAssetId}`
    if (progress?.resumable) {
      return {
        kind: 'resume',
        label: `Resume · ${formatDuration(ticksToSeconds(progress.positionTicks))}`,
        href,
        startOverHref: startOverPath(playableAssetId),
      }
    }
    return { kind: 'play', label: progress?.played ? 'Play again' : 'Play', href }
  }
  return { kind: 'details', label: 'View details', href: workPath(work) }
}
