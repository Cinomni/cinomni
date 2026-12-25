import { useCallback, useEffect, useId, useRef, useState, type PointerEvent, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { useQueryClient } from '@tanstack/react-query'
import type HlsType from 'hls.js'
import { playbackApi } from '@/api/endpoints'
import type { PlaybackPreferences, PlaybackTicket } from '@/api/types'
import { mediaUrl } from '@/lib/api'
import { cn } from '@/lib/cn'
import { secondsToTicks, ticksToSeconds } from '@/lib/format'
import { tokenStore } from '@/lib/token'
import { PlayIcon } from '@/ui/icons'
import { Spinner } from '@/ui/Spinner'
import { PictureInPictureControls } from './PictureInPictureControls'
import { PlayerControls } from './PlayerControls'
import { PlayerSettings, SUBTITLE_SIZES, type SubtitleSize } from './PlayerSettings'
import { SubtitleOverlay } from './SubtitleOverlay'
import { usePictureFrame } from './usePictureFrame'
import { usePlayerKeys } from './usePlayerKeys'
import { useSessionPictureArea } from './useSessionPictureArea'
import { useStageFullscreen } from './useStageFullscreen'
import { useStagePictureInPicture } from './useStagePictureInPicture'
import { seekableEnd, useVideoState } from './useVideoState'

/** How often a playing film tells the server where it is. The user guide states the same number. */
export const PROGRESS_INTERVAL_MS = 10_000
/** A seek is reported once the viewer has stopped moving, not on every step of a drag. */
const SEEK_REPORT_DEBOUNCE_MS = 800
/** Reloads hls.js gets for a stream that stopped answering — the first at once — before the whole session is reopened. */
const HLS_NETWORK_RETRY_DELAYS_MS: readonly number[] = [0, 1_000, 2_000]

/** How far from a decode error the viewer has to get, by playing or by a jump, before another one is worth recovering from. */
const MEDIA_RECOVERY_SECONDS = 5
/** From this far from the end, a series offers its next episode as a button. There is no credit detection. */
const NEXT_BUTTON_SECONDS = 90
const HIDE_CONTROLS_MS = 3_000
/**
 * How far past what a conversion has produced a seek may land and still wait for it, rather than start
 * the conversion again from there.
 */
const WAIT_FOR_CONVERSION_SECONDS = 30
/** How often a stream that is waited for is asked how far it has got, and how long it may stand still. */
const RESUME_POLL_MS = 500
const RESUME_PATIENCE_MS = 15_000
const SUBTITLE_SIZE_KEY = 'cinomni.player.subtitleSize'

function readSubtitleSize(): SubtitleSize {
  try {
    const stored = localStorage.getItem(SUBTITLE_SIZE_KEY)
    return SUBTITLE_SIZES.find((size) => size === stored) ?? 'medium'
  } catch {
    return 'medium'
  }
}

function writeSubtitleSize(size: SubtitleSize): void {
  try {
    localStorage.setItem(SUBTITLE_SIZE_KEY, size)
  } catch {
    // Blocked storage only costs remembering the size.
  }
}

interface VideoStageProps {
  ticket: PlaybackTicket
  /**
   * The stream is gone; the first argument is where the viewer was and what they were watching with, the second
   * whether they are asking for it back themselves, by pressing play.
   */
  onPlaybackError: (resume: PlaybackPreferences, askedFor?: boolean) => void
  /** Playback is under way (a frame has played): whatever was failing before has recovered. */
  onPlaying?: () => void
  /** The file ended. The last position is reported before this is called. */
  onEnded?: () => void
  /** Shown over the picture while the file is at its end. */
  endOverlay?: ReactNode
  /** Previous and next episode of a series; absent where there is none to go to. */
  onPrevious?: () => void
  onNext?: () => void
  /** The viewer picked a quality in the settings. */
  onQualityChosen?: (quality: string) => void
  /** Opens a new session with these preferences — an audio or quality change, or a seek past the conversion. */
  onRestart: (preferences: PlaybackPreferences) => void
  /**
   * Laid over the top of the picture and shown and hidden with the controls. Over it rather than above
   * it: a bar with a height of its own takes that height from the film, which then fits neither the
   * window nor the screen, and it would also be left behind when the stage goes full screen.
   */
  header?: ReactNode
  /** Laid under the controls, at the bottom of the picture, on the same terms as {@link header}. */
  footer?: ReactNode
}

/**
 * The picture and everything over it. Times the viewer sees are the file's: a conversion that started
 * part way through (the ticket's stream offset) plays from its own zero, so every position read off the
 * element is shifted back before it is shown, reported or compared with a subtitle cue.
 */
export function VideoStage({
  ticket,
  onPlaybackError,
  onPlaying,
  onEnded,
  endOverlay,
  onPrevious,
  onNext,
  onQualityChosen,
  onRestart,
  header,
  footer,
}: VideoStageProps) {
  const containerRef = useRef<HTMLDivElement>(null)
  // The picture (video, crop and subtitles) lives in `hostRef`, the only child of `slotRef`: it is the
  // node that moves into a picture-in-picture window and back, so nothing else may sit beside it.
  const slotRef = useRef<HTMLDivElement>(null)
  const hostRef = useRef<HTMLDivElement>(null)
  const videoRef = useRef<HTMLVideoElement>(null)
  const queryClient = useQueryClient()
  const settingsId = useId()
  const video = useVideoState(videoRef)
  // Read through a ref so a new callback identity does not tear down and re-attach the stream.
  const failRef = useRef(onPlaybackError)
  failRef.current = onPlaybackError
  const playingRef = useRef(onPlaying)
  playingRef.current = onPlaying
  const endedRef = useRef(onEnded)
  endedRef.current = onEnded
  const [ended, setEnded] = useState(false)

  const media = ticket.media ?? null
  // Black bars the file carries inside its frame are cropped away, so the film fills the stage the way
  // it would without them. The server decides where they are and whether its conversion already took
  // them out of the stream; this only fits the picture it names, and may learn it part way through.
  const { area: pictureArea } = useSessionPictureArea(ticket)
  const offset = ticksToSeconds(media?.streamOffsetTicks ?? 0)
  const duration = media?.durationTicks
    ? ticksToSeconds(media.durationTicks)
    : Number.isFinite(video.duration)
      ? offset + video.duration
      : Number.NaN
  // The resume point (stream time) until the stream reaches it. Nothing plays before then, because what
  // would play is the start of the film; and the place is the viewer's, never the zero the element is at,
  // which reported as theirs would lose it if they left in the meantime.
  const resumeAt = ticksToSeconds(ticket.resumePositionTicks) - offset
  const [resuming, setResuming] = useState<number | null>(resumeAt > 1 ? resumeAt : null)
  const resumingRef = useRef(resuming)
  resumingRef.current = resuming
  const position = offset + (resuming ?? video.currentTime)
  const positionRef = useRef(position)
  positionRef.current = position
  // What a reopened session needs to carry on where this one is; set once the choices below are known.
  const resumePreferencesRef = useRef<() => PlaybackPreferences>(() => ({}))
  // Paused by the viewer, as opposed to not playing yet; and a stream that is gone behind that pause.
  const heldRef = useRef(false)
  const lostRef = useRef(false)
  // The stream is gone: the server took a long silence for a dead player, its viewer ended it from elsewhere, or
  // nothing answers for it any more. A film that is playing is brought back at once. One the viewer has paused
  // waits for them to press play: a pause nobody is looking at must not take a slot, nor start by itself.
  const loseStream = useCallback(() => {
    if (heldRef.current) lostRef.current = true
    else failRef.current(resumePreferencesRef.current())
  }, [])
  // Where a seek is waiting for the stream to reach it (stream time): the resume point, or a seek just
  // past what a conversion has produced.
  const pendingSeek = useRef<number | null>(null)

  const displayable = media?.subtitleTracks.filter((t) => t.url !== null) ?? []
  const burnable = media?.subtitleTracks.filter((t) => t.url === null && t.canBurnIn) ?? []
  // A picture subtitle this stream carries in its video is "on" like any other, just not drawn here.
  const burnedIn = media?.burnedInSubtitle ?? null
  const initialSubtitle =
    burnedIn ?? (displayable.some((t) => t.index === ticket.selection.subtitle) ? ticket.selection.subtitle : null)
  const [subtitle, setSubtitle] = useState<number | null>(initialSubtitle)
  const lastSubtitle = useRef<number | null>(
    initialSubtitle ??
      displayable.find((t) => t.isDefault)?.index ??
      displayable[0]?.index ??
      burnable[0]?.index ??
      null,
  )
  const [subtitleSize, setSubtitleSize] = useState<SubtitleSize>(readSubtitleSize)
  const [settingsOpen, setSettingsOpen] = useState(false)
  // Closing the settings with the keyboard hands focus back to the button that opened them.
  const closeSettings = () => {
    setSettingsOpen(false)
    containerRef.current?.querySelector<HTMLButtonElement>('button[aria-controls="' + settingsId + '"]')?.focus()
  }
  const [controlsShown, setControlsShown] = useState(true)
  const hideTimer = useRef<number | undefined>(undefined)

  const play = useCallback(() => void videoRef.current?.play().catch(() => undefined), [])
  const finishResuming = useCallback(() => {
    if (resumingRef.current === null) return
    resumingRef.current = null
    setResuming(null)
    play()
  }, [play])

  const applyPendingSeek = useCallback(() => {
    const element = videoRef.current
    const target = pendingSeek.current
    if (!element || target === null) return
    // A file that states no length has an endless one, and can be sought all the same.
    const ready = ticket.method === 'DirectPlay' ? !Number.isNaN(element.duration) : seekableEnd(element) >= target
    if (!ready) return
    pendingSeek.current = null
    if (ticket.method !== 'DirectPlay' || target < element.duration - 5) element.currentTime = target
    finishResuming()
  }, [ticket.method, finishResuming])

  // The element's events say when there is more, but a browser may load nothing more until it plays, and a
  // file can end before the length on record. A stream that stands still is played from as near as it got.
  useEffect(() => {
    if (resuming === null) return
    let furthest = 0
    let waited = 0
    const timer = window.setInterval(() => {
      applyPendingSeek()
      const element = videoRef.current
      if (!element || resumingRef.current === null) return
      const reached = seekableEnd(element)
      waited = reached > furthest ? 0 : waited + RESUME_POLL_MS
      furthest = Math.max(furthest, reached)
      if (reached === 0 || waited < RESUME_PATIENCE_MS) return
      element.currentTime = Math.max(0, reached - 1)
      finishResuming()
    }, RESUME_POLL_MS)
    return () => window.clearInterval(timer)
  }, [resuming, applyPendingSeek, finishResuming])

  // Attach the source: native file for Direct Play, hls.js (with bearer auth) for HLS. hls.js is a
  // large dependency, so it is loaded lazily and only when a session actually needs it.
  useEffect(() => {
    const element = videoRef.current
    if (!element) return

    let destroyed = false
    let hls: HlsType | null = null
    let reloadTimer: number | undefined
    pendingSeek.current = resumingRef.current
    element.autoplay = resumingRef.current === null

    const onLoaded = () => {
      applyPendingSeek()
      if (resumingRef.current === null) play()
    }
    element.addEventListener('loadedmetadata', onLoaded)
    element.addEventListener('durationchange', applyPendingSeek)
    element.addEventListener('progress', applyPendingSeek)

    const playViaQueryToken = () => {
      // Direct Play, or native HLS (Safari): authenticate via the access_token query param.
      element.src = mediaUrl(ticket.streamUrl)
    }

    if (ticket.method === 'DirectPlay') {
      playViaQueryToken()
    } else {
      void import('hls.js').then(({ default: Hls }) => {
        if (destroyed) return
        if (!Hls.isSupported()) {
          playViaQueryToken()
          return
        }
        hls = new Hls({
          xhrSetup: (xhr) => {
            const token = tokenStore.get()
            if (token) xhr.setRequestHeader('Authorization', `Bearer ${token}`)
          },
        })
        // hls.js reports what it cannot recover from here, not on the <video> element: without this a
        // manifest that 404s or a segment that stops arriving left a black player and no way out. A
        // decode error and a network error each get one recovery attempt, which is what hls.js offers
        // for them; a second, or anything else fatal, ends on the "Playback stopped" screen.
        let recoveredAt: number | null = null
        let reloads = 0
        // A segment that arrives shows the network is healthy again: the next drop starts its tries afresh.
        // It says nothing about whether the browser can play it, which only getting away from that place does.
        hls.on(Hls.Events.FRAG_LOADED, () => {
          reloads = 0
        })
        hls.on(Hls.Events.ERROR, (_event, data) => {
          if (!data.fatal) return
          const playedOn = recoveredAt === null || Math.abs(element.currentTime - recoveredAt) > MEDIA_RECOVERY_SECONDS
          if (data.type === Hls.ErrorTypes.MEDIA_ERROR && playedOn) {
            recoveredAt = element.currentTime
            hls?.recoverMediaError()
            return
          }
          const delay = HLS_NETWORK_RETRY_DELAYS_MS[reloads]
          if (data.type === Hls.ErrorTypes.NETWORK_ERROR && delay !== undefined) {
            reloads++
            window.clearTimeout(reloadTimer)
            if (delay === 0) hls?.startLoad()
            else reloadTimer = window.setTimeout(() => hls?.startLoad(), delay)
            return
          }
          window.clearTimeout(reloadTimer)
          loseStream()
        })
        hls.loadSource(ticket.streamUrl)
        hls.attachMedia(element)
      })
    }

    return () => {
      destroyed = true
      element.removeEventListener('loadedmetadata', onLoaded)
      element.removeEventListener('durationchange', applyPendingSeek)
      element.removeEventListener('progress', applyPendingSeek)
      window.clearTimeout(reloadTimer)
      hls?.destroy()
    }
  }, [ticket, offset, applyPendingSeek, play, loseStream])

  // Report progress on a cadence and on pause, and end the session on leave. Positions are the file's.
  // The runtime reported is the server's, or the file's own when the browser plays it directly. A
  // converted stream's duration is only how much of it exists yet, so it is reported as unknown (0):
  // sent as the runtime, a viewer who caught up with a slow conversion read as having watched it all.
  const reportedDuration = media?.durationTicks
    ? ticksToSeconds(media.durationTicks)
    : ticket.method === 'DirectPlay' && Number.isFinite(video.duration)
      ? video.duration
      : 0
  const durationRef = useRef(reportedDuration)
  durationRef.current = reportedDuration
  useEffect(() => {
    const element = videoRef.current
    if (!element) return

    // Raised with every report of this session: a slow one that arrives after a newer one is ignored by
    // the server, so it cannot move the position back.
    let sequence = 0
    const body = (isHidden = document.visibilityState === 'hidden') => ({
      positionTicks: secondsToTicks(positionRef.current),
      durationTicks: secondsToTicks(durationRef.current),
      isPaused: element.paused,
      sequence: ++sequence,
      isHidden,
    })
    let left = false
    const report = async (): Promise<void> => {
      if (!Number.isFinite(positionRef.current)) return
      const receipt = await playbackApi.progress(ticket.sessionId, body()).catch(() => undefined)
      if (receipt?.streamEnded && !left && !finished) loseStream()
    }
    const reportNow = () => void report()
    // For a page that is going away or hidden: the request must outlive it, so it is a keepalive fetch.
    const reportOnLeave = (): Promise<void> =>
      Number.isFinite(positionRef.current)
        ? playbackApi.progressOnUnload(ticket.sessionId, body(true))
        : Promise.resolve()

    let seekTimer: number | undefined
    const reportAfterSeek = () => {
      window.clearTimeout(seekTimer)
      seekTimer = window.setTimeout(reportNow, SEEK_REPORT_DEBOUNCE_MS)
    }
    let finished = false
    const onEnded = () => {
      // Two `ended` events (some browsers fire a second after a seek to the end) are one ending.
      if (finished) return
      finished = true
      setEnded(true)
      void report().then(() => endedRef.current?.())
    }
    const onPause = () => {
      heldRef.current = true
      reportNow()
    }
    const onPlay = () => {
      heldRef.current = false
      if (lostRef.current) {
        lostRef.current = false
        failRef.current(resumePreferencesRef.current(), true)
        return
      }
      if (!finished) return
      finished = false
      setEnded(false)
    }
    // The first report does not wait for its turn: until there is one, the server cannot tell a player that died
    // from one in the background, and keeps its stream for longer.
    let announced = false
    const onPictureMoving = () => {
      playingRef.current?.()
      if (announced) return
      announced = true
      reportNow()
    }
    // In sight again, it says so at once: a page suspended for long finds out here that its stream is over.
    const onVisibility = () => {
      if (document.visibilityState === 'hidden') void reportOnLeave()
      else reportNow()
    }
    // Not sendBeacon: a beacon cannot carry the Authorization header, so the token went in the URL.
    const onPageHide = (event: PageTransitionEvent) => {
      void reportOnLeave()
      // A page the browser keeps for Back keeps its player too: closing the session now would leave it
      // showing a stream the server has ended. Coming back is handled as a drop below.
      if (!event.persisted) void playbackApi.stopOnUnload(ticket.sessionId)
    }
    const onPageShow = (event: PageTransitionEvent) => {
      if (event.persisted) loseStream()
    }

    const timer = window.setInterval(reportNow, PROGRESS_INTERVAL_MS)
    element.addEventListener('pause', onPause)
    element.addEventListener('seeked', reportAfterSeek)
    element.addEventListener('ended', onEnded)
    element.addEventListener('play', onPlay)
    element.addEventListener('playing', onPictureMoving)
    document.addEventListener('visibilitychange', onVisibility)
    window.addEventListener('pagehide', onPageHide)
    window.addEventListener('pageshow', onPageShow)

    return () => {
      left = true
      window.clearInterval(timer)
      window.clearTimeout(seekTimer)
      element.removeEventListener('pause', onPause)
      element.removeEventListener('seeked', reportAfterSeek)
      element.removeEventListener('ended', onEnded)
      element.removeEventListener('play', onPlay)
      element.removeEventListener('playing', onPictureMoving)
      document.removeEventListener('visibilitychange', onVisibility)
      window.removeEventListener('pagehide', onPageHide)
      window.removeEventListener('pageshow', onPageShow)
      // Leaving the player is often followed at once by leaving the page, which cancels an ordinary request:
      // the place was not saved, and the stream kept its slot until it was found idle minutes later.
      const lastReport = reportOnLeave()
      void playbackApi.stopOnUnload(ticket.sessionId)
      // Where the viewer lands next (Home, the title's page) reads resume positions: once the final
      // position is recorded, those reads are out of date.
      void lastReport.then(() =>
        Promise.all(
          [
            ['playback', 'in-progress'],
            ['playback', 'progress'],
            ['playback', 'continue'],
            ['playback', 'history'],
            ['playback', 'watch-states'],
            ['series'],
          ].map((queryKey) => queryClient.invalidateQueries({ queryKey })),
        ),
      )
    }
  }, [ticket.sessionId, queryClient, loseStream])

  // The controls fade away while the film plays untouched, and come back on any movement.
  const revealControls = useCallback(() => {
    setControlsShown(true)
    window.clearTimeout(hideTimer.current)
    hideTimer.current = window.setTimeout(() => setControlsShown(false), HIDE_CONTROLS_MS)
  }, [])
  useEffect(() => () => window.clearTimeout(hideTimer.current), [])
  // Playback starting (or resuming) begins the countdown too, so untouched controls do not stay up.
  useEffect(() => {
    if (!video.paused) revealControls()
  }, [video.paused, revealControls])
  const paused = video.paused && resuming === null
  const controlsVisible = controlsShown || paused || settingsOpen

  // What is playing now, carried over to the next stream. It is continuity, not a choice: the server must
  // not remember it, so the caller that does mean a pick overrides the matching keep flag.
  const currentPreferences = (): PlaybackPreferences => ({
    keepAudio: true,
    keepSubtitles: true,
    audioStreamIndex: ticket.selection.audio ?? undefined,
    quality: media?.quality,
    ...(subtitle === null ? { subtitlesOff: true } : { subtitleStreamIndex: subtitle }),
    startPositionTicks: secondsToTicks(positionRef.current),
  })

  resumePreferencesRef.current = currentPreferences

  const togglePlay = () => {
    const element = videoRef.current
    if (!element || resuming !== null) return
    if (element.paused) play()
    else element.pause()
  }

  const seekTo = (target: number) => {
    const element = videoRef.current
    if (!element) return
    const file = Math.max(0, Number.isFinite(duration) ? Math.min(target, duration - 1) : target)
    const local = file - offset
    if (ticket.method === 'DirectPlay') {
      pendingSeek.current = null
      element.currentTime = Math.max(0, local)
      finishResuming()
      return
    }
    const reached = seekableEnd(element)
    // A stream made for this session only reaches as far as it has got. Just ahead of that, wait for it;
    // further ahead or behind where it started, or once it is gone, start it again from there.
    if (local < 0 || local > reached + WAIT_FOR_CONVERSION_SECONDS || lostRef.current) {
      onRestart({
        ...currentPreferences(),
        startPositionTicks: secondsToTicks(file),
      })
      return
    }
    if (local > reached) {
      pendingSeek.current = local
      if (resuming !== null) setResuming(local)
      else element.currentTime = Math.max(0, reached - 1)
      return
    }
    pendingSeek.current = null
    element.currentTime = Math.max(0, local)
    finishResuming()
  }

  const setVolume = (volume: number) => {
    const element = videoRef.current
    if (!element) return
    element.volume = Math.min(1, Math.max(0, volume))
    element.muted = element.volume === 0
  }

  const toggleMute = () => {
    const element = videoRef.current
    if (!element) return
    element.muted = !element.muted
    if (!element.muted && element.volume === 0) element.volume = 0.5
  }

  const chooseSubtitle = (index: number | null) => {
    const track = media?.subtitleTracks.find((t) => t.index === index)
    // A picture track is drawn into the video by the server, and one already drawn in can only be taken
    // out the same way: both need a new stream, from where the viewer is.
    if ((track && track.url === null && track.canBurnIn) || (burnedIn !== null && index !== burnedIn)) {
      onRestart({
        ...currentPreferences(),
        ...(index === null
          ? { subtitlesOff: true, subtitleStreamIndex: undefined, keepSubtitles: false }
          : { subtitlesOff: undefined, subtitleStreamIndex: index, keepSubtitles: false }),
      })
      return
    }
    setSubtitle(index)
    if (index !== null) lastSubtitle.current = index
    // Remembered for the next time this title plays; a failure only costs that memory.
    void playbackApi.chooseSubtitle(ticket.sessionId, index).catch(() => undefined)
  }

  const toggleSubtitles = () => chooseSubtitle(subtitle === null ? lastSubtitle.current : null)

  const fullscreen = useStageFullscreen({
    containerRef,
    videoRef,
    cropped: pictureArea !== null,
  })
  const pictureInPicture = useStagePictureInPicture({
    slotRef,
    hostRef,
    videoRef,
    area: pictureArea,
    // The window has keyboard focus of its own; the one key a film needs there is play and pause. A key a
    // focused button takes for itself never reaches this.
    onKey: (event) => {
      if (event.key !== ' ' && event.key.toLowerCase() !== 'k') return
      event.preventDefault()
      togglePlay()
    },
  })
  const documentWindow = pictureInPicture.documentWindow
  // Measured where the picture is: in the stage, or in the picture-in-picture window it was moved to.
  const frame = usePictureFrame(hostRef, videoRef, pictureArea, documentWindow?.window ?? null)

  usePlayerKeys({
    onTogglePlay: togglePlay,
    onSkip: (delta) => seekTo(positionRef.current + delta),
    onVolume: (delta) => setVolume((videoRef.current?.volume ?? 1) + delta),
    onToggleMute: toggleMute,
    onToggleFullscreen: fullscreen.toggle,
    onToggleSubtitles: displayable.length + burnable.length > 0 ? toggleSubtitles : undefined,
    onPrevious,
    onNext,
    onEscape: settingsOpen ? closeSettings : fullscreen.fullWindow ? fullscreen.exitFullWindow : undefined,
    onActivity: revealControls,
  })

  // The picture, or the black around it: with the bars cropped away, much of the stage is not the video.
  const isPicture = (event: { target: EventTarget; currentTarget: EventTarget }) =>
    event.target === event.currentTarget ||
    (event.target instanceof Node && hostRef.current?.contains(event.target) === true)

  const onStagePointerUp = (event: PointerEvent<HTMLDivElement>) => {
    if (!isPicture(event)) return
    // A tap on a touch screen brings the controls back; a click with a mouse pauses or plays.
    if (event.pointerType === 'mouse') togglePlay()
    else if (controlsVisible && !video.paused) setControlsShown(false)
    else revealControls()
    if (settingsOpen) setSettingsOpen(false)
  }

  const subtitleUrl = displayable.find((t) => t.index === subtitle)?.url ?? null
  const availableEnd =
    ticket.method !== 'DirectPlay' && Number.isFinite(video.duration) && offset + video.duration < duration - 1
      ? offset + video.duration
      : null

  return (
    <div
      ref={containerRef}
      className={cn(
        // Filling the window stands in for full screen where only the bare video could go full screen.
        fullscreen.fullWindow ? 'fixed inset-0 z-50 h-dvh w-dvw' : 'relative h-full w-full',
        'flex items-center justify-center bg-black',
        !controlsVisible && 'cursor-none',
      )}
      onPointerMove={revealControls}
      onPointerUp={onStagePointerUp}
      onDoubleClick={(event) => {
        if (isPicture(event)) fullscreen.toggle()
      }}
    >
      <div ref={slotRef} className="contents">
        <div ref={hostRef} className="relative flex h-full w-full items-center justify-center bg-black">
          {/* Always this wrapper, measured or not, cropped or not, so the <video> keeps its place in the
              tree and the stream attached to it survives a frame arriving, even part way through. */}
          <div
            className={frame ? 'relative shrink-0 overflow-hidden' : 'flex h-full w-full items-center justify-center'}
            style={frame ? { width: frame.box.width, height: frame.box.height } : undefined}
          >
            <video
              ref={videoRef}
              playsInline
              onError={loseStream}
              className={frame ? 'absolute max-h-none max-w-none bg-black object-fill' : 'max-h-full w-full bg-black'}
              style={frame?.video}
              aria-label="Video player"
            />
          </div>
          {media && <SubtitleOverlay url={subtitleUrl} time={position} size={subtitleSize} raised={controlsVisible} />}
        </div>
      </div>

      {/* Always in the page, so a screen reader hears it when the picture leaves for its window. */}
      <p
        role="status"
        className="pointer-events-none absolute inset-x-0 top-1/2 -translate-y-1/2 text-center text-sm text-muted"
      >
        {documentWindow ? 'Playing in picture-in-picture' : ''}
      </p>
      {documentWindow &&
        createPortal(
          <PictureInPictureControls
            paused={paused}
            onTogglePlay={togglePlay}
            onReturn={pictureInPicture.toggle}
          />,
          documentWindow.controls,
        )}

      {header && (
        <div
          className={cn(
            'absolute inset-x-0 top-0 z-20 transition-opacity duration-300 motion-reduce:transition-none',
            fullscreen.fullWindow &&
              'pt-[env(safe-area-inset-top)] pr-[env(safe-area-inset-right)] pl-[env(safe-area-inset-left)]',
            controlsVisible ? 'opacity-100' : 'pointer-events-none opacity-0',
          )}
          onFocusCapture={revealControls}
        >
          {header}
        </div>
      )}

      {onNext &&
        !ended &&
        Number.isFinite(duration) &&
        duration - position <= NEXT_BUTTON_SECONDS &&
        duration - position > 0 && (
          // Opaque, or Firefox takes the click for its own button over the picture (see PlayerSettings).
          <button
            type="button"
            onClick={onNext}
            className="absolute bottom-28 right-4 z-10 rounded-control bg-white px-4 py-2 text-sm font-semibold text-black shadow-[var(--shadow-lift)] hover:bg-fg focus-visible:outline-2 focus-visible:outline-accent sm:right-6"
          >
            Next episode
          </button>
        )}

      {(resuming !== null || (video.waiting && !video.paused)) && !ended ? (
        <div className="pointer-events-none absolute inset-0 flex flex-col items-center justify-center gap-4">
          <Spinner className="size-12 text-fg/80" />
          {resuming !== null && resuming > WAIT_FOR_CONVERSION_SECONDS && (
            <p className="text-sm text-fg/80">Getting to where you left off…</p>
          )}
        </div>
      ) : (
        paused &&
        !ended &&
        controlsVisible && (
          <button
            type="button"
            onClick={togglePlay}
            aria-label="Play"
            className="absolute left-1/2 top-1/2 inline-flex size-18 -translate-x-1/2 -translate-y-1/2 items-center justify-center rounded-full bg-black/55 text-fg backdrop-blur transition-colors hover:bg-accent hover:text-on-accent focus-visible:outline-2 focus-visible:outline-accent"
          >
            <PlayIcon className="size-9 translate-x-0.5" />
          </button>
        )
      )}

      <div
        className={cn(
          'absolute inset-x-0 bottom-0 transition-opacity duration-300 motion-reduce:transition-none',
          fullscreen.fullWindow &&
            'pr-[env(safe-area-inset-right)] pb-[env(safe-area-inset-bottom)] pl-[env(safe-area-inset-left)]',
          controlsVisible ? 'opacity-100' : 'pointer-events-none opacity-0',
        )}
        onFocusCapture={revealControls}
      >
        <PlayerControls
          paused={paused}
          position={position}
          duration={duration}
          bufferedEnd={offset + video.bufferedEnd}
          availableEnd={availableEnd}
          volume={video.volume}
          muted={video.muted}
          subtitlesAvailable={displayable.length + burnable.length > 0}
          subtitlesOn={subtitle !== null}
          settingsOpen={settingsOpen}
          settingsId={settingsId}
          fullscreen={fullscreen.fullscreen}
          canPictureInPicture={pictureInPicture.available}
          pictureInPicture={pictureInPicture.active}
          onTogglePlay={togglePlay}
          onSeek={seekTo}
          onSkip={(delta) => seekTo(position + delta)}
          onVolume={setVolume}
          onToggleMute={toggleMute}
          onToggleSubtitles={toggleSubtitles}
          onToggleSettings={() => setSettingsOpen((open) => !open)}
          onToggleFullscreen={fullscreen.toggle}
          onPictureInPicture={pictureInPicture.toggle}
          onPrevious={onPrevious}
          onNext={onNext}
          settings={
            media ? (
              <PlayerSettings
                id={settingsId}
                media={media}
                audio={ticket.selection.audio}
                subtitle={subtitle}
                rate={video.playbackRate}
                subtitleSize={subtitleSize}
                onAudio={(index) =>
                  onRestart({
                    ...currentPreferences(),
                    audioStreamIndex: index,
                    keepAudio: false,
                  })
                }
                onSubtitle={chooseSubtitle}
                onQuality={(id) => {
                  onQualityChosen?.(id)
                  onRestart({ ...currentPreferences(), quality: id })
                }}
                onRate={(rate) => {
                  if (videoRef.current) videoRef.current.playbackRate = rate
                }}
                onSubtitleSize={(size) => {
                  setSubtitleSize(size)
                  writeSubtitleSize(size)
                }}
              />
            ) : null
          }
        />
        {/* The controls' gradient ends at black/90; the footer carries that on so it reads over any picture. */}
        {footer && <div className="bg-black/90">{footer}</div>}
      </div>

      {ended && endOverlay}
    </div>
  )
}
