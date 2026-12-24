import { Fragment, useCallback, useContext, useEffect, useId, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { catalogApi, libraryApi, playbackApi } from '@/api/endpoints'
import type { ClientCapability, NextUpEpisode, PlaybackPreferences, PlaybackTicket } from '@/api/types'
import { AuthContext } from '@/auth/context'
import { ApiError, errorMessage } from '@/lib/api'
import { formatEpisodeCode } from '@/lib/format'
import { workPath } from '@/lib/routes'
import { Badge } from '@/ui/Badge'
import { ErrorState } from '@/ui/ErrorState'
import { SourceOffer } from '@/components/SourceOffer'
import { ChevronLeftIcon, CloseIcon } from '@/ui/icons'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { detectCapability } from './capability'
import { EndOfPlayback } from './EndOfPlayback'
import { readQuality, writeQuality } from './qualityMemory'
import { isTransientFailure, maxReconnectAttempts, reconnectDelay } from './reconnect'
import { audioLabel } from './trackLabels'
import { VideoStage } from './VideoStage'

// The device capability doesn't change during a session; detect it once per tab.
let cachedCapability: ClientCapability | null = null
function capability(): ClientCapability {
  cachedCapability ??= detectCapability()
  return cachedCapability
}

/** The title text and the route back to it — one lookup shared by the header and the failure states below. */
function useTitleInfo(assetId: string) {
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

/** One page per file: opening another episode starts a fresh player, with none of the last one's state. */
export function PlayerPage() {
  const { assetId = '' } = useParams()
  return <PlayerSession key={assetId} assetId={assetId} />
}

/** What opening a session asked for, and a counter that makes asking again a new question. */
interface StartRequest {
  preferences: PlaybackPreferences | null
  nonce: number
}

function PlayerSession({ assetId }: { assetId: string }) {
  const title = useTitleInfo(assetId)
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const account = useContext(AuthContext)?.user
  const accountId = account?.id
  const isAdministrator = account?.isAdministrator ?? false
  // A stream that failed part way is not the same as one that never started, so it has its own state
  // and its own copy.
  const [streamFailed, setStreamFailed] = useState(false)
  // While a dropped stream is being brought back: which attempt, and whether it is waiting to make it.
  const [reconnect, setReconnect] = useState<{
    attempt: number
    waiting: boolean
  } | null>(null)
  const attempts = useRef(0)
  // Where the viewer was and what they were watching with when the stream last failed.
  const lastResume = useRef<PlaybackPreferences | null>(null)
  // What the viewer chose — an audio track, a quality, a seek past what a conversion reached. At first,
  // only what they asked of this page (start over) and the quality this device remembers; everything
  // else is the server's choice.
  const [request, setRequest] = useState<StartRequest>(() => {
    const quality = readQuality(accountId)
    const fromStart = searchParams.get('start') === '0'
    const preferences: PlaybackPreferences = {
      ...(fromStart ? { startPositionTicks: 0 } : {}),
      ...(quality ? { quality } : {}),
    }
    return {
      preferences: Object.keys(preferences).length > 0 ? preferences : null,
      nonce: 0,
    }
  })

  // "Start from the beginning" is a one-time request: kept in the address, a reload part way in would
  // start over again although the server holds the position reached.
  const askedToStart = searchParams.has('start')
  useEffect(() => {
    if (!askedToStart) return
    setSearchParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('start')
        return next
      },
      { replace: true },
    )
  }, [askedToStart, setSearchParams])

  const settings = useQuery({
    queryKey: ['playback', 'settings'],
    queryFn: ({ signal }) => playbackApi.settings(signal),
    staleTime: 60_000,
  })
  // Until the server has answered, the default it would give: the next episode follows by itself.
  const autoplay = settings.data?.autoplayNext ?? true

  const {
    data: ticket,
    isFetching,
    isError,
    error,
  } = useQuery({
    queryKey: ['playback', assetId, request.preferences, request.nonce],
    queryFn: () =>
      playbackApi.start({
        assetId,
        capability: capability(),
        ...(request.preferences ? { preferences: request.preferences } : {}),
      }),
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
    // Each fetch opens a new session — and, for a transcode, a new conversion on the server. Only the
    // viewer's own Retry may run it again; a blanket re-read (the realtime resync) must leave it alone.
    meta: { opensServerState: true },
  })

  const reopen = useCallback((preferences: PlaybackPreferences | null) => {
    setRequest((current) => ({ preferences, nonce: current.nonce + 1 }))
  }, [])

  // The stream dropped. Open the session again in a moment, at the same place with the same tracks, as
  // many times as the bound allows; past it the viewer gets the failure screen and a Retry.
  const dropped = useCallback((resume: PlaybackPreferences) => {
    lastResume.current = resume
    attempts.current += 1
    if (attempts.current > maxReconnectAttempts()) {
      setReconnect(null)
      setStreamFailed(true)
      return
    }
    setReconnect({ attempt: attempts.current, waiting: true })
  }, [])

  const attempt = reconnect?.waiting ? reconnect.attempt : null
  useEffect(() => {
    if (attempt === null) return
    let done = false
    const go = () => {
      if (done) return
      done = true
      setReconnect({ attempt, waiting: false })
      reopen(lastResume.current)
    }
    const timer = window.setTimeout(go, reconnectDelay(attempt))
    // The network coming back is the moment to try, not the end of the wait.
    window.addEventListener('online', go)
    return () => {
      done = true
      window.clearTimeout(timer)
      window.removeEventListener('online', go)
    }
  }, [attempt, reopen])

  // A reopened session that could not even start: the server is still restarting, or the network is
  // still out. That is another drop. An answer that will not change by waiting ends the recovery.
  const reconnecting = reconnect !== null
  const waiting = reconnect?.waiting ?? false
  useEffect(() => {
    if (!reconnecting || waiting || !isError || isFetching) return
    if (isTransientFailure(error) && lastResume.current) dropped(lastResume.current)
    else setReconnect(null)
  }, [reconnecting, waiting, isError, isFetching, error, dropped])

  const retry = () => {
    attempts.current = 0
    setStreamFailed(false)
    setReconnect(null)
    // A retry carries on from where the viewer was, if there was a stream; otherwise it is the first try again.
    reopen(lastResume.current ?? request.preferences)
  }

  // A remembered quality the server no longer knows would block every start; forget it and start plain.
  useEffect(() => {
    if (
      isError &&
      error instanceof ApiError &&
      error.code === 'playback.invalid_preference' &&
      request.preferences?.quality
    ) {
      writeQuality(accountId, 'original')
      reopen({ ...request.preferences, quality: undefined })
    }
  }, [isError, error, request.preferences, accountId, reopen])

  const isSeries = title.data?.isSeries ?? false
  const neighbours = useQuery({
    queryKey: ['playback', 'neighbours', assetId],
    queryFn: async () => {
      const [previous, next] = await Promise.all([playbackApi.previousBefore(assetId), playbackApi.nextAfter(assetId)])
      return { previous: previous ?? null, next: next ?? null }
    },
    enabled: isSeries,
    staleTime: 60_000,
    retry: false,
  })

  // One way out per file: a double click, or a click racing the countdown, must not open two episodes.
  const leaving = useRef(false)
  const goTo = useCallback(
    (episode: NextUpEpisode) => {
      if (leaving.current) return
      leaving.current = true
      void navigate(`/watch/${episode.assetId}`, { replace: true })
    },
    [navigate],
  )

  const backHref = title.data?.path ?? '/'
  const backLabel = title.data?.path ? 'Back to title' : 'Back to library'
  const [noticeDismissed, setNoticeDismissed] = useState(false)
  const notice = ticket && !noticeDismissed ? resolutionNotice(ticket.plan, isAdministrator) : null
  const header = (
    <PlayerHeader
      titleLabel={title.data?.label}
      backHref={backHref}
      ticket={ticket}
      notice={notice}
      onDismissNotice={() => setNoticeDismissed(true)}
    />
  )

  // A playing film gets the whole window, the way a 16:9 frame fills a 16:9 screen: the bar and the
  // source offer lie over it and fade with the controls instead of each taking a strip of its height.
  if (ticket && !isFetching && !isError && !streamFailed && !waiting) {
    const { previous, next } = neighbours.data ?? {
      previous: null,
      next: null,
    }
    return (
      <div className="h-dvh bg-black text-fg">
        <VideoStage
          key={ticket.sessionId}
          ticket={ticket}
          onPlaybackError={dropped}
          onPlaying={() => {
            attempts.current = 0
            setReconnect(null)
          }}
          onRestart={(preferences) => reopen(preferences)}
          onQualityChosen={(quality) => writeQuality(accountId, quality)}
          onPrevious={previous ? () => goTo(previous) : undefined}
          onNext={next ? () => goTo(next) : undefined}
          endOverlay={
            <EndOfPlayback
              assetId={assetId}
              title={title.data?.workTitle}
              backHref={backHref}
              backLabel={backLabel}
              autoplay={autoplay}
              onPlayNext={goTo}
              onReplay={() => reopen({ startPositionTicks: 0 })}
            />
          }
          header={header}
          footer={
            <p className="pb-2 text-center text-xs text-faint">
              <SourceOffer />
            </p>
          }
        />
        {reconnect && <ReconnectingNote />}
      </div>
    )
  }

  return (
    <div className="flex h-dvh flex-col bg-black text-fg">
      {header}
      <div className="flex min-h-0 flex-1 items-center justify-center">
        {reconnect ? (
          <Reconnecting
            attempt={reconnect.attempt}
            backHref={backHref}
            backLabel={backLabel}
            onTryNow={() => reopen(lastResume.current)}
          />
        ) : isFetching ? (
          <LoadingBlock size="lg" label={request.nonce > 0 ? 'Switching the stream' : 'Starting playback'} />
        ) : streamFailed && (isError || !ticket) ? (
          // The connection could not be brought back: the stream was fine once, so the title is not at fault.
          <PlaybackFailure
            title="Playback stopped"
            message={errorMessage(error, STREAM_FAILED_MESSAGE)}
            backHref={backHref}
            backLabel={backLabel}
            onRetry={retry}
          />
        ) : isError || !ticket ? (
          <PlaybackFailure
            title={
              isBusy(error)
                ? 'No stream is free right now'
                : isPreparing(error)
                  ? 'This title is being prepared'
                  : isMissing(error)
                    ? "This title isn't available right now"
                    : "This title can't be played"
            }
            message={errorMessage(error, 'The session could not be started.')}
            backHref={backHref}
            backLabel={backLabel}
            onRetry={retry}
          />
        ) : (
          // The only other way here: a stream that started and then failed (a playing one returned above).
          <StreamFailure sessionId={ticket.sessionId} backHref={backHref} backLabel={backLabel} onRetry={retry} />
        )}
      </div>
      <footer className="py-2 text-center text-xs text-faint">
        <SourceOffer />
      </footer>
    </div>
  )
}

/** The picture is back but the stream is still finding its feet: say so rather than leave a frozen frame. */
function ReconnectingNote() {
  return (
    <p
      role="status"
      className="pointer-events-none absolute left-1/2 top-16 z-40 -translate-x-1/2 rounded-control bg-black/80 px-3 py-1.5 text-sm text-muted"
    >
      Reconnecting…
    </p>
  )
}

/**
 * The stream dropped and the player is getting it back by itself: a network cut, the server restarting,
 * a session the server closed. The place is kept; this says so and offers the two things a viewer may want.
 */
function Reconnecting({
  attempt,
  backHref,
  backLabel,
  onTryNow,
}: {
  attempt: number
  backHref: string
  backLabel: string
  onTryNow: () => void
}) {
  return (
    <div role="status" className="flex max-w-sm flex-col items-center gap-3 px-4 text-center">
      <LoadingBlock size="lg" label="Reconnecting…" />
      <p className="text-sm text-muted">
        The connection was lost. Playback carries on from where you were as soon as it is back
        {attempt > 1 ? ` (attempt ${attempt})` : ''}.
      </p>
      <button
        type="button"
        onClick={onTryNow}
        className="rounded-control bg-elevated px-4 py-2 text-sm text-fg hover:bg-hover focus-visible:outline-2 focus-visible:outline-accent"
      >
        Try now
      </button>
      <Link to={backHref} className="text-sm text-muted underline-offset-4 hover:text-fg hover:underline">
        {backLabel}
      </Link>
    </div>
  )
}

const STREAM_FAILED_MESSAGE = 'Something interrupted this session partway through. Retry to start a new one.'

/**
 * A stream that stopped part way. The server may know why — a conversion slower than the video plays,
 * one the system killed for memory — and then says so in words for the viewer, with what an
 * administrator can change. Until that answer arrives, or when it has none, the generic copy stands.
 */
function StreamFailure({
  sessionId,
  backHref,
  backLabel,
  onRetry,
}: {
  sessionId: string
  backHref: string
  backLabel: string
  onRetry: () => void
}) {
  const { data } = useQuery({
    queryKey: ['playback-session', sessionId],
    queryFn: () => playbackApi.session(sessionId),
    retry: false,
    staleTime: Infinity,
  })

  return (
    <PlaybackFailure
      title="Playback stopped"
      message={data?.session.failure?.message ?? STREAM_FAILED_MESSAGE}
      backHref={backHref}
      backLabel={backLabel}
      onRetry={onRetry}
    />
  )
}

/** A refusal because the server is converting as much as it may: a "not now", not a broken title. */
function isBusy(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'playback.transcode_limit'
}

/** The file is not where the library says it is; the message says what to do about it. */
function isMissing(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'playback.source_missing'
}

/** The server cannot convert this file as fast as it plays and is preparing a copy; the message says when. */
function isPreparing(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'playback.preparing'
}

function PlaybackFailure({
  title,
  message,
  backHref,
  backLabel,
  onRetry,
}: {
  title: string
  message: string
  backHref: string
  backLabel: string
  onRetry: () => void
}) {
  return (
    <div className="flex flex-col items-center gap-3">
      <ErrorState title={title} message={message} onRetry={onRetry} />
      <Link to={backHref} className="text-sm text-muted underline-offset-4 hover:text-fg hover:underline">
        {backLabel}
      </Link>
    </div>
  )
}

/** "1280×720 · up to 4 Mbps" — what a conversion produces, when something caps it. */
function outputLabel(ticket: PlaybackTicket): string | null {
  const { targetMaxWidth, targetMaxHeight, targetBitrateKbps } = ticket.plan
  const parts: string[] = []
  if (targetMaxHeight) parts.push(targetMaxWidth ? `${targetMaxWidth}×${targetMaxHeight}` : `${targetMaxHeight} lines`)
  if (targetBitrateKbps) parts.push(`up to ${targetBitrateKbps / 1000} Mbps`)
  return parts.length > 0 ? parts.join(' · ') : null
}

const OUTPUT_CODEC_LABEL: Readonly<Record<string, string>> = {
  H264: 'H.264',
  Hevc: 'HEVC',
}
const AUDIO_CHANNELS_LABEL: Readonly<Record<number, string>> = {
  1: 'Mono',
  2: 'Stereo',
  6: '5.1',
  8: '7.1',
}

/**
 * What else a conversion produces — codec, tone mapping, cropped bars, burned-in subtitles, folded audio — as
 * label/value rows. Sessions planned before these were recorded carry none of them and add no rows.
 */
function producedRows(ticket: PlaybackTicket): { term: string; value: string }[] {
  const { outputCodec, toneMapped, burnInSubtitleIndex, audioChannels, streamCrop } = ticket.plan
  const rows: { term: string; value: string }[] = []
  if (outputCodec)
    rows.push({
      term: 'Video codec',
      value: OUTPUT_CODEC_LABEL[outputCodec] ?? outputCodec,
    })
  if (toneMapped) rows.push({ term: 'Dynamic range', value: 'HDR → SDR' })
  if (streamCrop) rows.push({ term: 'Black bars', value: 'Cropped out' })
  if (burnInSubtitleIndex !== undefined && burnInSubtitleIndex !== null) {
    rows.push({ term: 'Subtitles', value: 'Burned in' })
  }
  if (audioChannels) {
    rows.push({
      term: 'Audio channels',
      value: AUDIO_CHANNELS_LABEL[audioChannels] ?? `${audioChannels} channels`,
    })
  }
  return rows
}

/**
 * One line for a viewer whose 4K file plays smaller than it is: the server converts on its processor and
 * holds the picture to a height. An administrator is also told where that limit is set. Null when nothing
 * was held back.
 */
export function resolutionNotice(plan: PlaybackTicket['plan'], isAdministrator: boolean): string | null {
  const held = plan.decisions.find((d) => d.property === 'softwareMaxHeight' && d.verdict === 'fail')
  if (!held || plan.method !== 'Transcode') return null
  const cap = Number(held.expected)
  const source = Number(held.actual)
  if (!Number.isFinite(cap) || !Number.isFinite(source) || source <= cap) return null
  const base = `Playing at ${cap}p: this ${source}p video is converted on the server's processor, which is held to ${cap} lines.`
  return isAdministrator
    ? `${base} To raise it, change “Software encoder maximum resolution” under Console › Settings, or turn on hardware encoding.`
    : `${base} Ask the person who runs the server if you want it sharper.`
}

function PlayerHeader({
  titleLabel,
  backHref,
  ticket,
  notice,
  onDismissNotice,
}: {
  titleLabel?: string
  backHref: string
  ticket?: PlaybackTicket
  notice?: string | null
  onDismissNotice?: () => void
}) {
  const [showPlan, setShowPlan] = useState(false)
  const planPanelId = useId()
  const planButton = useRef<HTMLButtonElement>(null)
  // Escape closes the panel and hands focus back to the badge that opened it.
  useEffect(() => {
    if (!showPlan) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return
      setShowPlan(false)
      planButton.current?.focus()
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [showPlan])
  const plan = ticket?.plan
  const audio = ticket?.selection.audio ?? null
  const audioTrack = ticket?.media?.audioTracks.find((t) => t.index === audio)
  const output = ticket ? outputLabel(ticket) : null
  const produced = ticket ? producedRows(ticket) : []

  return (
    <>
      <header className="relative z-20 flex items-center justify-between gap-3 bg-linear-to-b from-black/80 to-transparent px-4 py-3">
        <Link
          to={backHref}
          className="inline-flex items-center gap-1 text-sm text-muted transition-colors hover:text-fg"
        >
          <ChevronLeftIcon className="size-5" /> Back
        </Link>
        {/* The only heading this route has: a player with no h1 leaves a screen reader with no
          statement of what is on screen. */}
        <h1 className="truncate text-sm font-medium">{titleLabel ?? 'Now playing'}</h1>
        <div className="flex items-center gap-2">
          {plan && (
            <button
              ref={planButton}
              type="button"
              onClick={() => setShowPlan((v) => !v)}
              aria-expanded={showPlan}
              aria-controls={planPanelId}
              aria-label={`Why ${plan.preparedCopy ? 'a prepared copy' : plan.method}?`}
            >
              <Badge tone={plan.method === 'DirectPlay' ? 'success' : 'info'}>
                {plan.preparedCopy ? 'Prepared copy' : plan.method}
              </Badge>
            </button>
          )}
        </div>

        {showPlan && plan && (
          <div
            id={planPanelId}
            className="absolute right-4 top-full z-10 mt-1 w-80 rounded-panel border border-line bg-surface p-4 text-sm shadow-[var(--shadow-lift)]"
          >
            <p className="mb-2 font-medium">Why {plan.preparedCopy ? 'a prepared copy' : plan.method}?</p>
            {plan.transcodeReasons.length > 0 ? (
              <ul className="list-inside list-disc space-y-1 text-muted">
                {plan.transcodeReasons.map((reason) => (
                  <li key={reason}>{reason}</li>
                ))}
              </ul>
            ) : (
              <p className="text-muted">The file plays as-is on this device — no conversion needed.</p>
            )}

            {plan.method === 'Transcode' && plan.accelerationReasons.length > 0 && (
              <div className="mt-3 border-t border-line pt-3">
                <p className="mb-1 flex items-center justify-between gap-2 font-medium">
                  Encoder
                  <Badge tone={plan.backend === 'Software' ? 'neutral' : 'accent'}>
                    {plan.backend === 'Software' ? 'Software' : `${plan.backend} · hardware`}
                  </Badge>
                </p>
                <ul className="list-inside list-disc space-y-1 text-muted">
                  {plan.accelerationReasons.map((reason) => (
                    <li key={reason}>{reason}</li>
                  ))}
                </ul>
              </div>
            )}

            <dl className="mt-3 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 border-t border-line pt-3 text-xs">
              <dt className="text-faint">Audio track</dt>
              <dd className="text-right text-fg">
                {audio === null ? 'Default' : audioTrack ? audioLabel(audioTrack) : `Track ${audio}`}
              </dd>
              {output && (
                <>
                  <dt className="text-faint">Converted to</dt>
                  <dd className="text-right text-fg">{output}</dd>
                </>
              )}
              {produced.map((row) => (
                <Fragment key={row.term}>
                  <dt className="text-faint">{row.term}</dt>
                  <dd className="text-right text-fg">{row.value}</dd>
                </Fragment>
              ))}
            </dl>
          </div>
        )}
      </header>
      {notice && (
        <div
          role="status"
          className="relative z-10 mx-4 flex items-start gap-2 rounded-control bg-black/70 px-3 py-2 text-xs text-muted"
        >
          <p className="min-w-0 flex-1">{notice}</p>
          <button
            type="button"
            onClick={onDismissNotice}
            aria-label="Dismiss this notice"
            className="shrink-0 rounded-control text-fg/80 hover:text-fg focus-visible:outline-2 focus-visible:outline-accent"
          >
            <CloseIcon className="size-4" />
          </button>
        </div>
      )}
    </>
  )
}
