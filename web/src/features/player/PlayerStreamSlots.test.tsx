import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { catalogApi, libraryApi, playbackApi } from '@/api/endpoints'
import type { HeldStream, MediaAssetDetail, PlaybackSessionDetail, PlaybackTicket } from '@/api/types'
import { ApiError } from '@/lib/api'
import { aWork } from '@/test/factories'
import { testQueryClient } from '@/test/render'
import { PlayerPage } from './PlayerPage'
import { reconnectPolicy } from './reconnect'

/** hls.js as far as the player uses it; the error handler it is given is what a dead stream calls. */
const hls = vi.hoisted(() => ({
  fail: null as ((event: string, data: { fatal: boolean; type: string }) => void) | null,
}))

vi.mock('hls.js', () => {
  class FakeHls {
    static Events = { ERROR: 'hlsError', FRAG_LOADED: 'fragLoaded' }
    static ErrorTypes = { NETWORK_ERROR: 'networkError', MEDIA_ERROR: 'mediaError' }
    static isSupported = () => true
    on(event: string, handler: (event: string, data: { fatal: boolean; type: string }) => void) {
      if (event === FakeHls.Events.ERROR) hls.fail = handler
    }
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
    streams: vi.fn(),
    endStream: vi.fn(),
  },
}))

const TICKS = 10_000_000

const TITLES: Readonly<Record<string, string>> = { 'asset-1': 'The New Film', 'asset-2': 'The Old Film' }

function aTicket(sessionId = 'session-1'): PlaybackTicket {
  return {
    sessionId,
    method: 'Transcode',
    streamUrl: `/api/playback/sessions/${sessionId}/hls/manifest.m3u8`,
    resumePositionTicks: 0,
    selection: { audio: null, subtitle: null },
    plan: {
      method: 'Transcode',
      transcodeReasons: [],
      decisions: [],
      backend: 'Software',
      accelerationReasons: [],
      decodeAccelerated: false,
    },
  }
}

function aHeldStream(overrides: Partial<HeldStream> = {}): HeldStream {
  return {
    sessionId: 'other-session',
    assetId: 'asset-2',
    isPaused: true,
    startedAt: new Date(Date.now() - 40 * 60_000).toISOString(),
    silentSeconds: 200,
    ...overrides,
  }
}

const refused = new ApiError(429, 'playback.transcode_limit', 'You already have as many streams as your account allows.')

function renderPlayer() {
  return render(
    <QueryClientProvider client={testQueryClient()}>
      <MemoryRouter initialEntries={['/watch/asset-1']}>
        <Routes>
          <Route path="/watch/:assetId" element={<PlayerPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

async function theVideo(): Promise<HTMLVideoElement> {
  const video = await screen.findByLabelText('Video player')
  if (!(video instanceof HTMLVideoElement)) throw new Error('not a video')
  return video
}

/** Playing at this many seconds, as the element says it. */
function playAt(video: HTMLVideoElement, seconds: number) {
  Object.defineProperty(video, 'currentTime', { configurable: true, value: seconds })
  act(() => {
    video.dispatchEvent(new Event('timeupdate'))
    video.dispatchEvent(new Event('play'))
    video.dispatchEvent(new Event('playing'))
  })
}

/** What hls.js says when nothing answers for the stream any more, each time the one now on the screen is lost. */
async function loseTheStream() {
  await waitFor(() => expect(hls.fail).not.toBeNull())
  const { fail } = hls
  hls.fail = null
  act(() => fail?.('hlsError', { fatal: true, type: 'otherError' }))
}

const theStart = (call: number) => vi.mocked(playbackApi.start).mock.calls[call]?.[0]

const { steadyMs } = reconnectPolicy

beforeEach(() => {
  reconnectPolicy.delaysMs = [0]
  reconnectPolicy.steadyMs = steadyMs
  hls.fail = null
  vi.mocked(libraryApi.asset).mockImplementation((id) =>
    Promise.resolve({ asset: { id, workId: id }, targetIds: [], unitIds: [], versions: [] } as unknown as MediaAssetDetail),
  )
  vi.mocked(catalogApi.get).mockImplementation((id) =>
    Promise.resolve(aWork({ id, kind: 'Movie', title: TITLES[id] ?? 'Unknown' })),
  )
  vi.mocked(playbackApi.start).mockResolvedValue(aTicket())
  vi.mocked(playbackApi.progress).mockResolvedValue(undefined)
  vi.mocked(playbackApi.progressOnUnload).mockResolvedValue(undefined)
  vi.mocked(playbackApi.stopOnUnload).mockResolvedValue(undefined)
  vi.mocked(playbackApi.session).mockRejectedValue(new Error('not found'))
  vi.mocked(playbackApi.streams).mockResolvedValue([])
  vi.mocked(playbackApi.endStream).mockResolvedValue(undefined)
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
  vi.restoreAllMocks()
})

describe('when no stream is free', () => {
  it('names the streams of this viewer that hold a slot, and ending one plays the film', async () => {
    vi.mocked(playbackApi.start).mockRejectedValueOnce(refused)
    vi.mocked(playbackApi.streams).mockResolvedValue([aHeldStream()])
    renderPlayer()

    expect(await screen.findByText('No stream is free right now')).toBeInTheDocument()
    const held = await screen.findByRole('listitem')
    expect(await within(held).findByText('The Old Film')).toBeInTheDocument()
    expect(within(held).getByText(/Paused.*started 40m ago.*nothing heard from it for 3 min/)).toBeInTheDocument()

    await userEvent.click(within(held).getByRole('button', { name: 'End and play here: The Old Film' }))

    expect(playbackApi.endStream).toHaveBeenCalledWith('other-session')
    expect(await screen.findByLabelText('Video player')).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(2)
  })

  it('says that none of them is theirs when others are watching, and nothing about whose they are', async () => {
    vi.mocked(playbackApi.start).mockRejectedValue(refused)
    renderPlayer()

    expect(await screen.findByText(/None of them is yours/)).toBeInTheDocument()
    expect(screen.queryByRole('listitem')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })

  it('still offers to end a stream whose title cannot be looked up, and says when ending it fails', async () => {
    vi.mocked(playbackApi.start).mockRejectedValue(refused)
    vi.mocked(playbackApi.streams).mockResolvedValue([aHeldStream({ assetId: 'gone', isPaused: false, silentSeconds: 4 })])
    vi.mocked(libraryApi.asset).mockRejectedValue(new ApiError(404, 'library.not_found', 'Not found'))
    vi.mocked(playbackApi.endStream).mockRejectedValue(new ApiError(503, 'unavailable', 'The server is busy.'))
    renderPlayer()

    const button = await screen.findByRole('button', { name: 'End and play here: A title that is not available any more' })
    expect(screen.getByText('Playing · started 40m ago')).toBeInTheDocument()
    await userEvent.click(button)

    expect(await screen.findByText('The server is busy.')).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(1)
  })

  it('says so when the list itself cannot be read', async () => {
    vi.mocked(playbackApi.start).mockRejectedValue(refused)
    vi.mocked(playbackApi.streams).mockRejectedValue(new ApiError(500, 'server', 'Something broke.'))
    renderPlayer()

    expect(await screen.findByText(/Your own streams could not be listed/)).toBeInTheDocument()
  })
})

describe('telling the server whether anybody can see the player', () => {
  it('reports the page as hidden in the background and as on the screen again as soon as it is', async () => {
    renderPlayer()
    const video = await theVideo()
    act(() => {
      video.dispatchEvent(new Event('pause'))
    })
    expect(vi.mocked(playbackApi.progress).mock.lastCall?.[1].isHidden).toBe(false)

    const state = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })
    expect(vi.mocked(playbackApi.progressOnUnload).mock.lastCall?.[1].isHidden).toBe(true)
    act(() => {
      video.dispatchEvent(new Event('pause'))
    })
    expect(vi.mocked(playbackApi.progress).mock.lastCall?.[1].isHidden).toBe(true)

    state.mockReturnValue('visible')
    vi.mocked(playbackApi.progress).mockClear()
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })
    expect(vi.mocked(playbackApi.progress).mock.lastCall?.[1].isHidden).toBe(false)
  })

  it('reports as soon as the film plays, so one that dies in its first seconds is known to have been watched', async () => {
    renderPlayer()
    const video = await theVideo()
    expect(playbackApi.progress).not.toHaveBeenCalled()

    playAt(video, 0)
    playAt(video, 1)

    expect(playbackApi.progress).toHaveBeenCalledTimes(1)
    expect(vi.mocked(playbackApi.progress).mock.lastCall?.[1].isHidden).toBe(false)
  })

  it('reports a page the browser keeps for Back as hidden, whatever it still says of itself', async () => {
    renderPlayer()
    await theVideo()

    act(() => {
      window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
    })

    expect(vi.mocked(playbackApi.progressOnUnload).mock.lastCall?.[1].isHidden).toBe(true)
  })
})

describe('a player whose stream the server has ended', () => {
  it('opens it again by itself at the same place when it was playing', async () => {
    renderPlayer()
    const video = await theVideo()
    playAt(video, 125)
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket('session-2'))
    vi.mocked(playbackApi.progress).mockResolvedValue({ streamEnded: true })

    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(theStart(0)?.continues).toBeUndefined()
    expect(theStart(1)?.continues).toEqual({ sessionId: 'session-1', automatic: true })
    expect(theStart(1)?.preferences?.startPositionTicks).toBe(125 * TICKS)
  })

  it('waits for the viewer when it was paused, and carries on where they were when they press play', async () => {
    renderPlayer()
    const video = await theVideo()
    playAt(video, 125)
    vi.mocked(playbackApi.progress).mockResolvedValue({ streamEnded: true })
    act(() => {
      video.dispatchEvent(new Event('pause'))
    })
    await waitFor(() => expect(playbackApi.progress).toHaveBeenCalled())
    // The playlist of a stream that is over is gone too, and hls.js gives up on it: still no reason to start.
    await loseTheStream()
    expect(playbackApi.start).toHaveBeenCalledTimes(1)
    expect(screen.queryByText('Reconnecting…')).not.toBeInTheDocument()

    act(() => {
      video.dispatchEvent(new Event('play'))
    })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(theStart(1)?.continues).toEqual({ sessionId: 'session-1', automatic: false })
    expect(theStart(1)?.preferences?.startPositionTicks).toBe(125 * TICKS)
  })

  it.each([
    ['the file itself cannot be read any more', (video: HTMLVideoElement) => video.dispatchEvent(new Event('error'))],
    ['the page comes back from Back', () => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))],
  ])('waits for the viewer when it was paused and %s', async (_, lose) => {
    renderPlayer()
    const video = await theVideo()
    playAt(video, 125)
    act(() => {
      video.dispatchEvent(new Event('pause'))
    })

    act(() => {
      lose(video)
    })
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
    expect(playbackApi.start).toHaveBeenCalledTimes(1)

    act(() => {
      video.dispatchEvent(new Event('play'))
    })
    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(theStart(1)?.preferences?.startPositionTicks).toBe(125 * TICKS)
  })

  it('does not take up again a conversion the server says cannot be kept up, and says why', async () => {
    reconnectPolicy.delaysMs = [0, 0, 0]
    vi.mocked(playbackApi.session).mockResolvedValue({
      session: { failure: { code: 'playback.out_of_memory', message: 'The server ran out of memory converting this.' } },
    } as unknown as PlaybackSessionDetail)
    renderPlayer()
    playAt(await theVideo(), 125)

    await loseTheStream()

    expect(await screen.findByText('The server ran out of memory converting this.')).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(1)
    await userEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(2))
    expect(theStart(1)?.preferences?.startPositionTicks).toBe(125 * TICKS)
  })

  it('gives up on a stream that dies again soon after each time it is brought back', async () => {
    reconnectPolicy.delaysMs = [0, 0, 0]
    let opened = 0
    vi.mocked(playbackApi.start).mockImplementation(() => Promise.resolve(aTicket(`session-${++opened}`)))
    renderPlayer()

    for (let round = 1; round <= 4; round++) {
      await waitFor(() => expect(opened).toBe(round))
      playAt(await theVideo(), 125)
      await loseTheStream()
    }

    expect(await screen.findByText('Playback stopped')).toBeInTheDocument()
    expect(opened).toBe(4)
  })

  it('counts from the start again once a stream that was brought back has played on', async () => {
    reconnectPolicy.delaysMs = [0]
    reconnectPolicy.steadyMs = 20
    let opened = 0
    vi.mocked(playbackApi.start).mockImplementation(() => Promise.resolve(aTicket(`session-${++opened}`)))
    renderPlayer()

    for (let round = 1; round <= 3; round++) {
      await waitFor(() => expect(opened).toBe(round))
      playAt(await theVideo(), 125)
      await act(() => new Promise((resolve) => setTimeout(resolve, 60)))
      await loseTheStream()
    }

    await waitFor(() => expect(opened).toBe(4))
    expect(screen.queryByText('Playback stopped')).not.toBeInTheDocument()
  })

  it('shows the stream that Try now opened, and opens no other when the wait runs out', async () => {
    reconnectPolicy.delaysMs = [400]
    renderPlayer()
    playAt(await theVideo(), 125)
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket('session-2'))
    await loseTheStream()

    await userEvent.click(await screen.findByRole('button', { name: 'Try now' }))

    expect(await screen.findByLabelText('Video player', undefined, { timeout: 250 })).toBeInTheDocument()
    await act(() => new Promise((resolve) => setTimeout(resolve, 600)))
    expect(playbackApi.start).toHaveBeenCalledTimes(2)
    expect(theStart(1)?.continues).toEqual({ sessionId: 'session-1', automatic: false })
  })

  it('keeps trying after that play when the network is not back yet, as a laptop that has just woken up', async () => {
    reconnectPolicy.delaysMs = [0, 0]
    renderPlayer()
    const video = await theVideo()
    playAt(video, 125)
    vi.mocked(playbackApi.progress).mockResolvedValue({ streamEnded: true })
    act(() => {
      video.dispatchEvent(new Event('pause'))
    })
    await act(() => Promise.resolve())
    vi.mocked(playbackApi.start).mockRejectedValueOnce(new TypeError('Failed to fetch'))
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket('session-2'))

    act(() => {
      video.dispatchEvent(new Event('play'))
    })

    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(3))
    expect(theStart(2)?.continues).toEqual({ sessionId: 'session-1', automatic: false })
    expect(await screen.findByLabelText('Video player')).toBeInTheDocument()
  })

  it('leaves it ended when the viewer did that from elsewhere, until they ask for it here', async () => {
    renderPlayer()
    const video = await theVideo()
    playAt(video, 125)
    vi.mocked(playbackApi.start).mockRejectedValueOnce(
      new ApiError(409, 'playback.stream_ended', 'You ended this stream from another device or tab.'),
    )
    vi.mocked(playbackApi.progress).mockResolvedValue({ streamEnded: true })

    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    expect(await screen.findByText('You ended this stream')).toBeInTheDocument()
    expect(playbackApi.start).toHaveBeenCalledTimes(2)
    await userEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(playbackApi.start).toHaveBeenCalledTimes(3))
    expect(theStart(2)?.continues).toEqual({ sessionId: 'session-1', automatic: false })
    expect(theStart(2)?.preferences?.startPositionTicks).toBe(125 * TICKS)
  })
})

describe('leaving while the stream is being prepared', () => {
  it('ends the session the server opened for somebody who has already gone', async () => {
    let answer: (ticket: PlaybackTicket) => void = () => undefined
    vi.mocked(playbackApi.start).mockReturnValue(new Promise((resolve) => (answer = resolve)))
    const { unmount } = renderPlayer()
    await waitFor(() => expect(playbackApi.start).toHaveBeenCalled())

    unmount()
    expect(playbackApi.stopOnUnload).not.toHaveBeenCalled()
    answer(aTicket('late-session'))

    await waitFor(() => expect(playbackApi.stopOnUnload).toHaveBeenCalledWith('late-session'))
  })
})
