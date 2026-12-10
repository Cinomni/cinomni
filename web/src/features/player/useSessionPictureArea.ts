import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { PictureArea, PictureCrop, PictureCropStatus, PlaybackTicket } from '@/api/types'
import { narrowPictureArea, narrowPictureCrop } from './pictureFrame'

/** How often a player whose film was not looked at yet asks again. */
export const PICTURE_POLL_INTERVAL_MS = 5_000
/** How long it keeps asking: a few seconds of work for one file, even behind a queue or a conversion. */
export const PICTURE_POLL_WINDOW_MS = 3 * 60_000
/** The most it asks, whatever the clock says. */
export const PICTURE_POLL_LIMIT = PICTURE_POLL_WINDOW_MS / PICTURE_POLL_INTERVAL_MS

const STILL_PENDING: PictureCropStatus = { pictureCrop: 'Pending', pictureArea: null }

export interface SessionPicture {
  crop: PictureCrop
  /** The picture for the player to crop to; null unless {@link crop} is `Player`. */
  area: PictureArea | null
}

/**
 * Where this session's black bars are taken away, and the picture the player crops to. A film nobody had
 * looked at when the session opened is next in the server's queue: the player asks again on a slow,
 * bounded cadence and crops once the bars are found. Only the player's own crop can arrive late; how
 * the stream itself was cropped was settled when the session opened.
 */
export function useSessionPictureArea(ticket: PlaybackTicket): SessionPicture {
  const media = ticket.media ?? null
  const initial = narrowPictureCrop(media?.pictureCrop, media?.pictureArea)
  const [startedAt] = useState(() => Date.now())

  const { data } = useQuery({
    queryKey: ['playback', 'picture-area', ticket.sessionId],
    queryFn: ({ signal }) => playbackApi.pictureArea(ticket.sessionId, signal),
    enabled: initial === 'Pending',
    // Nothing to ask the moment the session opens: the first question waits one interval.
    initialData: STILL_PENDING,
    initialDataUpdatedAt: startedAt,
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
    refetchInterval: (query) => {
      const answered = narrowPictureCrop(query.state.data?.pictureCrop, null) !== 'Pending'
      const asked = query.state.dataUpdateCount + query.state.errorUpdateCount
      const expired = Date.now() - startedAt >= PICTURE_POLL_WINDOW_MS
      return answered || asked >= PICTURE_POLL_LIMIT || expired ? false : PICTURE_POLL_INTERVAL_MS
    },
  })

  const asking = initial === 'Pending'
  const crop = asking ? narrowPictureCrop(data.pictureCrop, null) : initial
  const source = asking ? data.pictureArea : media?.pictureArea
  return { crop, area: crop === 'Player' ? narrowPictureArea(source) : null }
}
