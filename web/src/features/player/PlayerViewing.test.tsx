import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { catalogApi, libraryApi, playbackApi } from '@/api/endpoints'
import type { MediaAssetDetail, NextUpEpisode, PlaybackTicket } from '@/api/types'
import { ApiError } from '@/lib/api'
import { AuthContext } from '@/auth/context'
import { aCurrentUser, anAuthContext, aWork, anEpisode } from '@/test/factories'
import { testQueryClient } from '@/test/render'
import { PlayerPage } from './PlayerPage'
import { resetCancelledAutoplay } from './EndOfPlayback'
import { reconnectPolicy } from './reconnect'

vi.mock('@/lib/realtime', () => ({ openRealtimeStream: vi.fn(() => () => undefined) }))

vi.mock('hls.js', () => {
  class FakeHls {
    static Events = { ERROR: 'hlsError', FRAG_LOADED: 'fragLoaded' }
    static ErrorTypes = { NETWORK_ERROR: 'networkError', MEDIA_ERROR: 'mediaError' }
    static isSupported = () => true
    on() {}
    loadSource() {}
    attachMedia() {}
    destroy() {}
    startLoad() {}
    recoverMediaError() {}
  }
  return { default: FakeHls }
})

vi.mock('@/api/endpoints', () => ({
  catalogApi: { get: vi.fn(), episode: vi.fn() },
  libraryApi: { asset: vi.fn() },
  playbackApi: {
    start: vi.fn(),
    progress: vi.fn(),
    progressOnUnload: vi.fn(),
    stopOnUnload: vi.fn(),
    session: vi.fn(),
    settings: vi.fn(),
    nextAfter: vi.fn(),
    previousBefore: vi.fn(),
    chooseSubtitle: vi.fn(),
  },
}))

const TICKS = 10_000_000

function anAssetDetail(unitIds: string[]): MediaAssetDetail {
  return {
    asset: {
      id: 'asset-1',
      workId: 'work-1',
      state: 'Active',
      primaryVersionId: 'version-1',
      createdAt: '2026-07-01T00:00:00Z',
      unitIds,
    },
    targetIds: [],
    unitIds,
    versions: [],
  }
}

function aTicket(overrides: Partial<PlaybackTicket> = {}): PlaybackTicket {
  return {
    sessionId: 'session-1',
    method: 'DirectPlay',
    streamUrl: '/api/playback/sessions/session-1/stream',
    resumePositionTicks: 0,
    selection: { audio: null, subtitle: null },
    plan: {
      method: 'DirectPlay',
      transcodeReasons: [],
      decisions: [],
      backend: 'Software',
      accelerationReasons: [],
      decodeAccelerated: false,
    },
    ...overrides,
  }
}

function anEpisodeAfter(overrides: Partial<NextUpEpisode> = {}): NextUpEpisode {
  return {
    workId: 'work-1',
    unitId: 'unit-2',
    assetId: 'asset-2',
    seasonNumber: 1,
    episodeNumber: 2,
    episodeTitle: 'The Second',
    resumePositionTicks: 0,
    ...overrides,
  }
}

function LocationProbe({ onChange }: { onChange: (path: string) => void }) {
  const location = useLocation()
  onChange(location.pathname + location.search)
  return null
}

/** The player on its real route, so the navigations it makes can be counted. */
function renderPlayer(path = '/watch/asset-1') {
  const visited: string[] = []
  const queryClient = testQueryClient()
  const view = render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[path]}>
        <LocationProbe onChange={(visit) => visited.at(-1) !== visit && visited.push(visit)} />
        <Routes>
          <Route path="/watch/:assetId" element={<PlayerPage />} />
          <Route path="*" element={<p>Elsewhere</p>} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  )
  return { ...view, visited, queryClient }
}

function aSeriesTitle() {
  vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Series', title: 'A Show' }))
  vi.mocked(libraryApi.asset).mockResolvedValue(anAssetDetail(['unit-1']))
  vi.mocked(catalogApi.episode).mockResolvedValue(anEpisode({ seasonNumber: 1, number: 1 }))
}

async function theVideo(): Promise<HTMLVideoElement> {
  const video = await screen.findByLabelText('Video player')
  if (!(video instanceof HTMLVideoElement)) throw new Error('not a video')
  return video
}

beforeEach(() => {
  resetCancelledAutoplay()
  reconnectPolicy.delaysMs = []
  vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Movie', title: 'A Film' }))
  vi.mocked(libraryApi.asset).mockResolvedValue(anAssetDetail(['work-1']))
  vi.mocked(playbackApi.start).mockResolvedValue(aTicket())
  vi.mocked(playbackApi.progress).mockResolvedValue(undefined)
  vi.mocked(playbackApi.stopOnUnload).mockResolvedValue(undefined)
  vi.mocked(playbackApi.progressOnUnload).mockResolvedValue(undefined)
  vi.mocked(playbackApi.session).mockRejectedValue(new Error('not found'))
  vi.mocked(playbackApi.settings).mockResolvedValue({
    audioLanguage: null,
    subtitleMode: 'Forced',
    subtitleLanguage: null,
    autoplayNext: true,
    saved: true,
  })
  vi.mocked(playbackApi.nextAfter).mockResolvedValue(undefined)
  vi.mocked(playbackApi.previousBefore).mockResolvedValue(undefined)
})

afterEach(() => {
  vi.useRealTimers()
  localStorage.clear()
})

describe('the end of a file', () => {
  async function playUntilEnded() {
    const view = renderPlayer()
    const video = await theVideo()
    act(() => {
      video.dispatchEvent(new Event('ended'))
    })
    return { ...view, video }
  }

  it('reports the last position, then offers the next episode with a countdown', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())

    await playUntilEnded()

    expect(await screen.findByText('S01E02 · The Second')).toBeInTheDocument()
    expect(screen.getByText('Starts in 10 s')).toBeInTheDocument()
    expect(playbackApi.progress).toHaveBeenCalled()
    expect(screen.getByRole('button', { name: 'Play now' })).toHaveFocus()
  })

  it('opens the next episode once when the countdown runs out, however many times the file says it ended', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    const { video, visited } = await playUntilEnded()
    expect(await screen.findByText('S01E02 · The Second')).toBeInTheDocument()
    act(() => {
      video.dispatchEvent(new Event('ended'))
    })

    for (let second = 0; second < 12; second++) {
      await act(async () => {
        await vi.advanceTimersByTimeAsync(1_000)
      })
    }

    expect(visited.filter((visit) => visit === '/watch/asset-2')).toHaveLength(1)
  })

  it('opens it once when Play now is clicked twice in a row', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    const { visited } = await playUntilEnded()

    const playNow = await screen.findByRole('button', { name: 'Play now' })
    fireEvent.click(playNow)
    fireEvent.click(playNow)

    await waitFor(() => expect(visited).toContain('/watch/asset-2'))
    expect(visited.filter((visit) => visit === '/watch/asset-2')).toHaveLength(1)
  })

  it('starts nothing by itself after Cancel, and Play next episode then starts it exactly once', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    const { visited } = await playUntilEnded()
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel' }))

    await act(async () => {
      await vi.advanceTimersByTimeAsync(30_000)
    })
    expect(visited).toEqual(['/watch/asset-1'])
    expect(screen.getByText('Automatic start cancelled.')).toBeInTheDocument()

    const next = screen.getByRole('button', { name: 'Play next episode' })
    fireEvent.click(next)
    fireEvent.click(next)
    await waitFor(() => expect(visited).toContain('/watch/asset-2'))
    expect(visited.filter((visit) => visit === '/watch/asset-2')).toHaveLength(1)
  })

  it('cancels with Escape', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    await playUntilEnded()
    await screen.findByText('Starts in 10 s')

    fireEvent.keyDown(window, { key: 'Escape' })

    expect(await screen.findByText('Automatic start cancelled.')).toBeInTheDocument()
    expect(screen.queryByText(/Starts in/)).not.toBeInTheDocument()
  })

  it('does not start the episode by itself when the viewer turned autoplay off, but still offers it', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    vi.mocked(playbackApi.settings).mockResolvedValue({
      audioLanguage: null,
      subtitleMode: 'Forced',
      subtitleLanguage: null,
      autoplayNext: false,
      saved: true,
    })
    const { visited } = await playUntilEnded()

    expect(await screen.findByRole('button', { name: 'Play next episode' })).toBeInTheDocument()
    expect(screen.queryByText(/Starts in/)).not.toBeInTheDocument()
    expect(visited).toEqual(['/watch/asset-1'])
  })

  it('says it is over, and offers Play again, when nothing follows', async () => {
    await playUntilEnded()

    expect(await screen.findByText('You finished A Film')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Back to title' })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Play again' }))
    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(vi.mocked(playbackApi.start).mock.lastCall?.[0].preferences).toEqual({ startPositionTicks: 0 })
  })

  it('says so, with a way to try again, when the next episode cannot be looked up', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockRejectedValue(new ApiError(500, 'server', 'The server failed.'))
    await playUntilEnded()

    expect(await screen.findByText('The server failed.')).toBeInTheDocument()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }))
    expect(await screen.findByText('S01E02 · The Second')).toBeInTheDocument()
  })
})

describe('previous and next episode', () => {
  it('offers both buttons for a series, goes to the next with N, and only once', async () => {
    aSeriesTitle()
    vi.mocked(playbackApi.nextAfter).mockResolvedValue(anEpisodeAfter())
    vi.mocked(playbackApi.previousBefore).mockResolvedValue(anEpisodeAfter({ assetId: 'asset-0', episodeNumber: 0 }))
    const { visited } = renderPlayer()

    expect(await screen.findByRole('button', { name: 'Previous episode' })).toBeInTheDocument()
    fireEvent.keyDown(window, { key: 'n' })
    fireEvent.keyDown(window, { key: 'n' })

    await waitFor(() => expect(visited).toContain('/watch/asset-2'))
    expect(visited.filter((visit) => visit === '/watch/asset-2')).toHaveLength(1)
  })

  it('offers neither for a film', async () => {
    renderPlayer()
    await theVideo()

    expect(screen.queryByRole('button', { name: 'Previous episode' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Next episode' })).not.toBeInTheDocument()
    expect(playbackApi.nextAfter).not.toHaveBeenCalled()
  })
})

describe('keeping the place', () => {
  it('keeps the session when the page goes into the back/forward cache', async () => {
    renderPlayer()
    await theVideo()

    act(() => {
      window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
    })

    expect(playbackApi.progressOnUnload).toHaveBeenCalled()
    expect(playbackApi.stopOnUnload).not.toHaveBeenCalled()
  })

  it('sends a report on pagehide that outlives the page, then the stop', async () => {
    renderPlayer()
    await theVideo()

    act(() => {
      window.dispatchEvent(new Event('pagehide'))
    })

    expect(playbackApi.progressOnUnload).toHaveBeenCalledWith(
      'session-1',
      expect.objectContaining({ positionTicks: expect.any(Number), sequence: expect.any(Number) }),
    )
    expect(playbackApi.stopOnUnload).toHaveBeenCalledWith('session-1')
  })

  it('leaves the player with requests that outlive the page, in case that is left at once too', async () => {
    const { unmount } = renderPlayer()
    const video = await theVideo()
    Object.defineProperty(video, 'currentTime', { configurable: true, value: 42 })
    act(() => {
      video.dispatchEvent(new Event('timeupdate'))
    })

    unmount()

    expect(playbackApi.progressOnUnload).toHaveBeenLastCalledWith(
      'session-1',
      expect.objectContaining({ positionTicks: 42 * TICKS }),
    )
    expect(playbackApi.stopOnUnload).toHaveBeenCalledWith('session-1')
  })

  it('sends a report when the tab goes to the background', async () => {
    renderPlayer()
    await theVideo()
    const state = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')

    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    expect(playbackApi.progressOnUnload).toHaveBeenCalledTimes(1)
    state.mockRestore()
  })

  it('reports a seek once the viewer has stopped moving, not on every step', async () => {
    renderPlayer()
    const video = await theVideo()
    vi.mocked(playbackApi.progress).mockClear()
    vi.useFakeTimers()

    act(() => {
      for (let i = 0; i < 5; i++) video.dispatchEvent(new Event('seeked'))
    })
    expect(playbackApi.progress).not.toHaveBeenCalled()
    act(() => {
      vi.advanceTimersByTime(1_000)
    })

    expect(playbackApi.progress).toHaveBeenCalledTimes(1)
  })

  it('numbers its reports so a late one can be told from a newer one', async () => {
    renderPlayer()
    const video = await theVideo()
    vi.mocked(playbackApi.progress).mockClear()

    act(() => {
      video.dispatchEvent(new Event('pause'))
      video.dispatchEvent(new Event('pause'))
    })

    const sequences = vi.mocked(playbackApi.progress).mock.calls.map(([, body]) => body.sequence)
    expect(sequences).toEqual([1, 2])
  })
})

describe('carrying on where the viewer left off', () => {
  const play = vi.fn(() => Promise.resolve())

  beforeEach(() => {
    play.mockClear()
    vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(play)
  })

  afterEach(() => vi.mocked(HTMLMediaElement.prototype.play).mockRestore())

  const aRemuxedFilm = (streamOffset: number) =>
    aTicket({
      method: 'Remux',
      streamUrl: '/api/playback/sessions/session-1/hls/manifest.m3u8',
      resumePositionTicks: 1800 * TICKS,
      media: {
        audioTracks: [],
        subtitleTracks: [],
        qualities: [],
        quality: 'original',
        streamOffsetTicks: streamOffset * TICKS,
        durationTicks: 7200 * TICKS,
        burnedInSubtitle: null,
      },
    })

  /** Says how much of the stream exists, the way a growing playlist does. */
  function reach(video: HTMLVideoElement, seconds: number) {
    Object.defineProperty(video, 'seekable', { configurable: true, value: { length: 1, start: () => 0, end: () => seconds } })
    act(() => {
      video.dispatchEvent(new Event('durationchange'))
    })
  }

  it('plays nothing until the stream reaches the place, and then plays from it', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aRemuxedFilm(0))
    renderPlayer()
    const video = await theVideo()

    // The start of the film is ready long before the place: playing it would be the wrong film to the eye.
    reach(video, 600)
    act(() => {
      video.dispatchEvent(new Event('loadedmetadata'))
    })
    expect(play).not.toHaveBeenCalled()
    expect(video.autoplay).toBe(false)
    expect(screen.getByText('Getting to where you left off…')).toBeInTheDocument()
    expect(screen.getByRole('slider', { name: 'Seek' })).toHaveAttribute('aria-valuetext', '30:00 of 2:00:00')

    reach(video, 1806)
    expect(video.currentTime).toBe(1800)
    expect(play).toHaveBeenCalledTimes(1)
    expect(screen.queryByText('Getting to where you left off…')).not.toBeInTheDocument()
  })

  it('never reports the start of the film as the place of a viewer who leaves in the meantime', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aRemuxedFilm(0))
    renderPlayer()
    reach(await theVideo(), 600)

    act(() => {
      window.dispatchEvent(new Event('pagehide'))
    })

    expect(playbackApi.progressOnUnload).toHaveBeenCalledWith(
      'session-1',
      expect.objectContaining({ positionTicks: 1800 * TICKS }),
    )
  })

  it('seeks inside a stream that begins at the keyframe before the place', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aRemuxedFilm(1794))
    renderPlayer()
    const video = await theVideo()

    reach(video, 12)

    expect(video.currentTime).toBe(6)
    expect(play).toHaveBeenCalledTimes(1)
  })

  it('waits as long as the stream keeps growing, and plays from as near as it got when it stands still', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aRemuxedFilm(0))
    renderPlayer()
    const video = await theVideo()
    vi.useFakeTimers()
    // A seek that ends the wait and starts another gives the clock above to the timer as well.
    fireEvent.change(screen.getByRole('slider', { name: 'Seek' }), { target: { value: '20' } })

    for (let seconds = 1; seconds <= 4; seconds++) {
      Object.defineProperty(video, 'seekable', { configurable: true, value: { length: 1, start: () => 0, end: () => seconds * 4 } })
      act(() => {
        vi.advanceTimersByTime(10_000)
      })
    }
    expect(play).not.toHaveBeenCalled()

    act(() => {
      vi.advanceTimersByTime(20_000)
    })
    expect(play).toHaveBeenCalledTimes(1)
    expect(video.currentTime).toBe(15)
  })

  it('resumes a file played as it is even when it does not say how long it is', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ resumePositionTicks: 1800 * TICKS }))
    renderPlayer()
    const video = await theVideo()
    Object.defineProperty(video, 'duration', { configurable: true, value: Number.POSITIVE_INFINITY })

    act(() => {
      video.dispatchEvent(new Event('loadedmetadata'))
    })

    expect(video.currentTime).toBe(1800)
    expect(play).toHaveBeenCalled()
  })

  it('opens the stream again further on instead of waiting for a long way to be copied', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aRemuxedFilm(1794))
    renderPlayer()
    reach(await theVideo(), 60)

    fireEvent.change(screen.getByRole('slider', { name: 'Seek' }), { target: { value: '6000' } })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(vi.mocked(playbackApi.start).mock.lastCall?.[0].preferences).toMatchObject({ startPositionTicks: 6000 * TICKS })
  })
})

describe('Start from the beginning, and the quality of this device', () => {
  it('asks for the start when the page was opened with start=0', async () => {
    renderPlayer('/watch/asset-1?start=0')
    await theVideo()

    expect(vi.mocked(playbackApi.start).mock.calls[0]?.[0].preferences).toEqual({ startPositionTicks: 0 })
  })

  it('drops start=0 from the address once it has been asked for, so a reload does not start over', async () => {
    const { visited } = renderPlayer('/watch/asset-1?start=0')
    await theVideo()

    await waitFor(() => expect(visited.at(-1)).not.toContain('start='))
    expect(vi.mocked(playbackApi.start)).toHaveBeenCalledTimes(1)
  })

  it('opens with the quality this account picked on this device', async () => {
    localStorage.setItem('cinomni.player.quality.u-1', '720p')
    const queryClient = testQueryClient()
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={anAuthContext(aCurrentUser())}>
          <MemoryRouter initialEntries={['/watch/asset-1']}>
            <Routes>
              <Route path="/watch/:assetId" element={<PlayerPage />} />
            </Routes>
          </MemoryRouter>
        </AuthContext.Provider>
      </QueryClientProvider>,
    )
    await theVideo()

    expect(vi.mocked(playbackApi.start).mock.calls[0]?.[0].preferences).toEqual({ quality: '720p' })
  })
})

describe('4K held to a lower resolution', () => {
  const held = aTicket({
    method: 'Transcode',
    streamUrl: '/api/playback/sessions/session-1/hls/manifest.m3u8',
    plan: {
      method: 'Transcode',
      transcodeReasons: [],
      decisions: [{ property: 'softwareMaxHeight', expected: '1080', actual: '2160', verdict: 'fail' }],
      backend: 'Software',
      accelerationReasons: [],
      decodeAccelerated: false,
      targetMaxHeight: 1080,
    },
  })

  it('says what happened in one line the viewer can dismiss', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(held)
    renderPlayer()

    expect(await screen.findByText(/Playing at 1080p: this 2160p video is converted/)).toBeInTheDocument()
    expect(screen.getByText(/Ask the person who runs the server/)).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Dismiss this notice' }))
    expect(screen.queryByText(/Playing at 1080p/)).not.toBeInTheDocument()
  })

  it('says nothing for a stream that was not held back', async () => {
    renderPlayer()
    await theVideo()
    expect(screen.queryByText(/Playing at/)).not.toBeInTheDocument()
  })
})

describe('a stream that drops', () => {
  beforeEach(() => {
    reconnectPolicy.delaysMs = [0, 0, 0]
  })

  it('shows Reconnecting, opens a new session at the same place with the same tracks, and plays on', async () => {
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ selection: { audio: 2, subtitle: null } }))
    renderPlayer()
    const video = await theVideo()
    Object.defineProperty(video, 'currentTime', { configurable: true, value: 125 })
    act(() => {
      video.dispatchEvent(new Event('timeupdate'))
    })
    vi.mocked(playbackApi.start).mockResolvedValue(
      aTicket({ sessionId: 'session-2', selection: { audio: 2, subtitle: null } }),
    )

    act(() => {
      video.dispatchEvent(new Event('error'))
    })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    const preferences = vi.mocked(playbackApi.start).mock.calls[1]?.[0].preferences
    expect(preferences?.audioStreamIndex).toBe(2)
    expect(preferences?.startPositionTicks).toBe(125 * TICKS)
    const again = await theVideo()
    act(() => {
      again.dispatchEvent(new Event('playing'))
    })
    expect(screen.queryByText('Reconnecting…')).not.toBeInTheDocument()
    expect(screen.queryByText('Playback stopped')).not.toBeInTheDocument()
  })

  it('keeps trying while the server is still starting up, and gives up with a Retry after the bound', async () => {
    renderPlayer()
    const video = await theVideo()
    vi.mocked(playbackApi.start).mockRejectedValue(new ApiError(503, 'unavailable', 'Service unavailable'))

    act(() => {
      video.dispatchEvent(new Event('error'))
    })

    expect(await screen.findByText('Playback stopped')).toBeInTheDocument()
    // The first session, plus one new one for each wait the bound allows.
    expect(playbackApi.start).toHaveBeenCalledTimes(1 + 3)
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()

    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ sessionId: 'session-3' }))
    await userEvent.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByLabelText('Video player')).toBeInTheDocument()
  })

  it('does not ask again for an answer that waiting will not change', async () => {
    renderPlayer()
    const video = await theVideo()
    vi.mocked(playbackApi.start).mockRejectedValue(
      new ApiError(
        422,
        'playback.source_missing',
        'This title is not available right now. Ask the person who runs the server to check it.',
      ),
    )

    act(() => {
      video.dispatchEvent(new Event('error'))
    })

    expect(await screen.findByText("This title isn't available right now")).toBeInTheDocument()
    expect(screen.getByText(/Ask the person who runs the server/)).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(2)
  })

  it('tries at once when the network comes back instead of waiting out the delay', async () => {
    reconnectPolicy.delaysMs = [60_000]
    renderPlayer()
    const video = await theVideo()
    act(() => {
      video.dispatchEvent(new Event('error'))
    })
    expect(await screen.findByText('Reconnecting…')).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(1)

    act(() => {
      window.dispatchEvent(new Event('online'))
    })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
  })

  it('goes to the failure screen when the title is missing at the first try', async () => {
    vi.mocked(playbackApi.start).mockRejectedValue(
      new ApiError(
        422,
        'playback.source_missing',
        'This title is not available right now. Ask the person who runs the server to check it.',
      ),
    )

    renderPlayer()

    expect(await screen.findByText("This title isn't available right now")).toBeInTheDocument()
  })
})

describe('focus goes back to what opened a panel', () => {
  it('returns to the settings button when Escape closes the settings', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.start).mockResolvedValue(
      aTicket({
        media: {
          audioTracks: [{ index: 1, language: 'en', codec: 'aac', channels: 2, isDefault: true }],
          subtitleTracks: [],
          qualities: [{ id: 'original', maxWidth: null, maxHeight: null, maxBitrateKbps: null }],
          quality: 'original',
          streamOffsetTicks: 0,
          durationTicks: 100 * TICKS,
        },
      }),
    )
    renderPlayer()
    await theVideo()

    const settings = screen.getByRole('button', { name: 'Settings' })
    await user.click(settings)
    expect(settings).toHaveAttribute('aria-expanded', 'true')
    fireEvent.keyDown(window, { key: 'Escape' })

    await waitFor(() => expect(settings).toHaveAttribute('aria-expanded', 'false'))
    expect(settings).toHaveFocus()
  })

  it('returns to the Why badge when Escape closes its panel', async () => {
    const user = userEvent.setup()
    renderPlayer()
    await theVideo()

    const badge = screen.getByRole('button', { name: 'Why DirectPlay?' })
    await user.click(badge)
    expect(screen.getByText(/plays as-is on this device/)).toBeInTheDocument()
    fireEvent.keyDown(window, { key: 'Escape' })

    await waitFor(() => expect(screen.queryByText(/plays as-is on this device/)).not.toBeInTheDocument())
    expect(badge).toHaveFocus()
  })
})
