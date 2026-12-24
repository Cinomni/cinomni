import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { catalogApi, libraryApi, playbackApi } from '@/api/endpoints'
import type { PictureArea, PlaybackMedia, PlaybackTicket } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { aWork } from '@/test/factories'
import { PlayerPage } from './PlayerPage'
import { PICTURE_POLL_INTERVAL_MS, PICTURE_POLL_LIMIT, PICTURE_POLL_WINDOW_MS } from './useSessionPictureArea'

vi.mock('hls.js', () => {
  class FakeHls {
    static Events = { ERROR: 'hlsError' }
    static ErrorTypes = { NETWORK_ERROR: 'networkError', MEDIA_ERROR: 'mediaError' }
    static isSupported = () => true
    on() {}
    loadSource() {}
    attachMedia() {}
    destroy() {}
  }
  return { default: FakeHls }
})

vi.mock('@/api/endpoints', () => ({
  catalogApi: { get: vi.fn(), episode: vi.fn() },
  libraryApi: { asset: vi.fn() },
  playbackApi: {
    start: vi.fn(),
    progress: vi.fn(),
    stopOnUnload: vi.fn(),
    progressOnUnload: vi.fn(),
    settings: vi.fn(),
    nextAfter: vi.fn(),
    previousBefore: vi.fn(),
    subtitles: vi.fn(),
    chooseSubtitle: vi.fn(),
    pictureArea: vi.fn(),
  },
}))

const TICKS = 10_000_000
const AREA: PictureArea = { left: 0, top: 0.1278, width: 1, height: 0.7435 }

function aMedia(overrides: Partial<PlaybackMedia> = {}): PlaybackMedia {
  return {
    audioTracks: [{ index: 1, language: 'eng', codec: 'aac', channels: 6, isDefault: true }],
    subtitleTracks: [],
    qualities: [{ id: 'original', maxWidth: null, maxHeight: null, maxBitrateKbps: null }],
    quality: 'original',
    streamOffsetTicks: 0,
    durationTicks: 7200 * TICKS,
    ...overrides,
  }
}

function aTicket(media: Partial<PlaybackMedia> = {}): PlaybackTicket {
  return {
    sessionId: 'session-1',
    method: 'DirectPlay',
    streamUrl: '/api/playback/sessions/session-1/stream',
    resumePositionTicks: 0,
    selection: { audio: 1, subtitle: null },
    plan: {
      method: 'DirectPlay',
      transcodeReasons: [],
      decisions: [],
      backend: 'Software',
      accelerationReasons: [],
      decodeAccelerated: false,
    },
    media: aMedia(media),
  }
}

/** jsdom has no ResizeObserver; this one reports the stage a maximised browser leaves, when asked to. */
function stubResizeObserver(): () => void {
  const observed: Array<() => void> = []
  vi.stubGlobal(
    'ResizeObserver',
    class {
      constructor(private readonly callback: ResizeObserverCallback) {}
      observe() {
        observed.push(() =>
          this.callback([{ contentRect: { width: 1920, height: 917 } } as ResizeObserverEntry], this as never),
        )
      }
      disconnect() {}
      unobserve() {}
    },
  )
  return () => act(() => observed.forEach((report) => report()))
}

/** The stage and the stream both report their sizes, as they do once a film is loaded. */
function measure(video: HTMLElement, reportStage: () => void) {
  Object.defineProperty(video, 'videoWidth', { configurable: true, value: 1920 })
  Object.defineProperty(video, 'videoHeight', { configurable: true, value: 1080 })
  reportStage()
  act(() => {
    video.dispatchEvent(new Event('loadedmetadata'))
  })
}

beforeEach(() => {
  vi.mocked(playbackApi.settings).mockResolvedValue({
    audioLanguage: null,
    subtitleMode: 'Forced',
    subtitleLanguage: null,
    autoplayNext: true,
    saved: false,
  })
  vi.mocked(playbackApi.nextAfter).mockResolvedValue(undefined)
  vi.mocked(playbackApi.previousBefore).mockResolvedValue(undefined)
  vi.mocked(libraryApi.asset).mockResolvedValue({
    asset: {
      id: 'asset-1',
      workId: 'work-1',
      state: 'Active',
      primaryVersionId: 'version-1',
      createdAt: '2026-07-01T00:00:00Z',
      unitIds: ['work-1'],
    },
    targetIds: [],
    unitIds: ['work-1'],
    versions: [],
  })
  vi.mocked(catalogApi.get).mockResolvedValue(aWork({ id: 'work-1', kind: 'Movie', title: 'A Title' }))
  vi.mocked(playbackApi.progress).mockResolvedValue(undefined)
  vi.mocked(playbackApi.stopOnUnload).mockResolvedValue(undefined)
  vi.mocked(playbackApi.progressOnUnload).mockResolvedValue(undefined)
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined)
  vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => undefined)
})

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  vi.mocked(playbackApi.pictureArea).mockReset()
  Reflect.deleteProperty(window, 'documentPictureInPicture')
  Reflect.deleteProperty(document, 'pictureInPictureEnabled')
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'requestPictureInPicture')
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'webkitEnterFullscreen')
  document.head.querySelector('meta[name="viewport"]')?.remove()
})

describe('PlayerPage picture learnt part way through', () => {
  it('PlayerPage_crops_a_film_once_its_bars_are_found_during_the_session', async () => {
    // Arrange — nobody had looked at this film when it started; the second time the player asks, the
    // bars have been found.
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const reportStage = stubResizeObserver()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Pending', pictureArea: null }))
    vi.mocked(playbackApi.pictureArea)
      .mockResolvedValueOnce({ pictureCrop: 'Pending', pictureArea: null })
      .mockResolvedValue({ pictureCrop: 'Player', pictureArea: AREA })
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')
    expect(playbackApi.pictureArea).not.toHaveBeenCalled()

    // Act
    await act(() => vi.advanceTimersByTimeAsync(PICTURE_POLL_INTERVAL_MS))
    await act(() => vi.advanceTimersByTimeAsync(PICTURE_POLL_INTERVAL_MS))
    measure(video, reportStage)

    // Assert — cropped like a film whose bars were known from the start, on the very same element, so
    // the stream attached to it plays on.
    await waitFor(() => expect(video.parentElement).toHaveClass('overflow-hidden'))
    expect(screen.getByLabelText('Video player')).toBe(video)
    expect(video.parentElement).toHaveStyle({ width: '1920px', height: '803px' })
    expect(playbackApi.pictureArea).toHaveBeenCalledTimes(2)
    expect(playbackApi.pictureArea).toHaveBeenCalledWith('session-1', expect.anything())

    // Answered: it stops asking.
    await act(() => vi.advanceTimersByTimeAsync(PICTURE_POLL_INTERVAL_MS * 3))
    expect(playbackApi.pictureArea).toHaveBeenCalledTimes(2)
  })

  it('PlayerPage_stops_asking_about_bars_nobody_finds', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Pending', pictureArea: null }))
    vi.mocked(playbackApi.pictureArea).mockResolvedValue({ pictureCrop: 'Pending', pictureArea: null })
    renderWithProviders(<PlayerPage />)
    await screen.findByLabelText('Video player')

    await act(() => vi.advanceTimersByTimeAsync(PICTURE_POLL_WINDOW_MS + PICTURE_POLL_INTERVAL_MS))
    const asked = vi.mocked(playbackApi.pictureArea).mock.calls.length
    await act(() => vi.advanceTimersByTimeAsync(PICTURE_POLL_WINDOW_MS))

    expect(asked).toBeGreaterThan(0)
    expect(asked).toBeLessThanOrEqual(PICTURE_POLL_LIMIT)
    expect(playbackApi.pictureArea).toHaveBeenCalledTimes(asked)
  })

  it('PlayerPage_never_crops_a_stream_the_conversion_already_cropped', async () => {
    // Even a ticket that also names an area: cropping it again would cut the film itself.
    const reportStage = stubResizeObserver()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Stream', pictureArea: AREA }))
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')

    measure(video, reportStage)

    expect(video.parentElement).not.toHaveClass('overflow-hidden')
    expect(video).toHaveClass('max-h-full', 'w-full')
    expect(playbackApi.pictureArea).not.toHaveBeenCalled()
  })
})

describe('PlayerPage picture-in-picture', () => {
  /**
   * A Document Picture-in-Picture window: a real second document whose keys reach the window, closed the
   * way Chromium closes one. `open` resolves the request; left alone, the window opens at once.
   */
  function stubDocumentPictureInPicture({ deferred = false } = {}) {
    const frame = document.createElement('iframe')
    document.body.append(frame)
    const pipDocument = frame.contentDocument
    const view = frame.contentWindow
    if (!pipDocument || !view) throw new Error('jsdom gave the frame no document')
    // The window measures the picture with its own observer: the same stand-in as the page's.
    Object.defineProperty(view, 'ResizeObserver', { configurable: true, value: globalThis.ResizeObserver })
    const pageEvents = new EventTarget()
    const targetOf = (type: string): EventTarget => (type === 'pagehide' ? pageEvents : view)
    const close = vi.fn(() => pageEvents.dispatchEvent(new Event('pagehide')))
    const pipWindow = {
      document: pipDocument,
      addEventListener: (type: string, listener: EventListener, options?: AddEventListenerOptions) =>
        targetOf(type).addEventListener(type, listener, options),
      removeEventListener: (type: string, listener: EventListener) => targetOf(type).removeEventListener(type, listener),
      close,
    } as unknown as Window
    let open: () => void = () => undefined
    const requestWindow = vi.fn(
      () =>
        new Promise<Window>((resolve) => {
          open = () => resolve(pipWindow)
          if (!deferred) open()
        }),
    )
    Object.defineProperty(window, 'documentPictureInPicture', { configurable: true, value: { requestWindow } })
    return { pipDocument, view, requestWindow, close, frame, open: () => open() }
  }

  it('PlayerPage_moves_a_cropped_picture_into_a_document_window_and_back_without_stopping_it', async () => {
    // Arrange
    const reportStage = stubResizeObserver()
    const { pipDocument, requestWindow, frame } = stubDocumentPictureInPicture()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')
    measure(video, reportStage)

    // Act
    fireEvent.click(screen.getByRole('button', { name: 'Picture in picture' }))

    // Assert — the same element, still cropped, now in the window, sized to the film's own shape.
    expect(await screen.findByText('Playing in picture-in-picture')).toBeInTheDocument()
    expect(video.ownerDocument).toBe(pipDocument)
    expect(requestWindow).toHaveBeenCalledWith({ width: 480, height: 201 })
    // The window measures the picture again with an observer of its own, a moment after it has taken it.
    // Read directly: jest-dom refuses an element whose document belongs to another window.
    await waitFor(() => {
      reportStage()
      expect(video.parentElement?.classList.contains('overflow-hidden')).toBe(true)
    })
    expect(video.parentElement?.style.width).toBe('1920px')
    const controls = within(pipDocument.body)
    // jsdom never starts playing, so the window offers to play; its button plays the film it holds.
    const play = vi.mocked(HTMLMediaElement.prototype.play)
    play.mockClear()
    act(() => controls.getByRole('button', { name: 'Play' }).click())
    expect(play.mock.contexts).toContain(video)

    // The window's own button brings it back, to its place in the player.
    act(() => controls.getByRole('button', { name: 'Back to the player' }).click())
    await waitFor(() => expect(video.ownerDocument).toBe(document))
    expect(screen.getByLabelText('Video player')).toBe(video)
    expect(screen.queryByText('Playing in picture-in-picture')).not.toBeInTheDocument()
    frame.remove()
  })

  it('PlayerPage_says_the_picture_is_in_its_window_and_presses_the_button_while_it_is', async () => {
    const { frame } = stubDocumentPictureInPicture()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    renderWithProviders(<PlayerPage />)
    await screen.findByLabelText('Video player')
    const button = screen.getByRole('button', { name: 'Picture in picture' })
    // A polite live region that is already there, so the change is heard.
    const status = screen.getByRole('status')
    expect(status).toHaveTextContent('')
    expect(button).toHaveAttribute('aria-pressed', 'false')

    fireEvent.click(button)

    await waitFor(() => expect(status).toHaveTextContent('Playing in picture-in-picture'))
    expect(button).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(button)
    await waitFor(() => expect(button).toHaveAttribute('aria-pressed', 'false'))
    expect(status).toHaveTextContent('')
    frame.remove()
  })

  it('PlayerPage_leaves_space_on_a_focused_button_in_the_window_to_that_button', async () => {
    // Arrange
    const { pipDocument, view, frame } = stubDocumentPictureInPicture()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    renderWithProviders(<PlayerPage />)
    await screen.findByLabelText('Video player')
    fireEvent.click(screen.getByRole('button', { name: 'Picture in picture' }))
    await screen.findByText('Playing in picture-in-picture')
    const play = vi.mocked(HTMLMediaElement.prototype.play)
    play.mockClear()
    // An event of the window's own realm: jsdom refuses one built by another window's constructor.
    const WindowKeyboardEvent = (view as unknown as typeof globalThis).KeyboardEvent
    const space = () => new WindowKeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true })

    // Act / Assert — Space on the window's "Back to the player" button is that button's, not the film's.
    act(() => {
      within(pipDocument.body).getByRole('button', { name: 'Back to the player' }).dispatchEvent(space())
    })
    expect(play).not.toHaveBeenCalled()

    // Anywhere else in the window it plays and pauses.
    act(() => {
      pipDocument.body.dispatchEvent(space())
    })
    expect(play).toHaveBeenCalledTimes(1)
    frame.remove()
  })

  it('PlayerPage_closes_a_window_that_opens_after_the_player_has_gone', async () => {
    const { pipDocument, close, frame, open } = stubDocumentPictureInPicture({ deferred: true })
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    const { unmount } = renderWithProviders(<PlayerPage />)
    await screen.findByLabelText('Video player')
    fireEvent.click(screen.getByRole('button', { name: 'Picture in picture' }))

    unmount()
    await act(async () => open())

    expect(close).toHaveBeenCalledTimes(1)
    expect(pipDocument.querySelector('video')).toBeNull()
    frame.remove()
  })

  it('PlayerPage_takes_its_window_down_when_the_player_goes', async () => {
    const { pipDocument, close, frame } = stubDocumentPictureInPicture()
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    const { unmount } = renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')
    fireEvent.click(screen.getByRole('button', { name: 'Picture in picture' }))
    await screen.findByText('Playing in picture-in-picture')

    // Closing after the player has unmounted puts the picture back where it came from, without an error.
    expect(() => unmount()).not.toThrow()

    expect(close).toHaveBeenCalledTimes(1)
    expect(pipDocument.querySelector('video')).toBeNull()
    expect(video.ownerDocument).toBe(document)
    frame.remove()
  })

  it('PlayerPage_sends_an_uncropped_picture_to_the_browsers_own_window', async () => {
    const { requestWindow, frame } = stubDocumentPictureInPicture()
    Object.defineProperty(document, 'pictureInPictureEnabled', { configurable: true, value: true })
    const requestPictureInPicture = vi.fn(() => Promise.resolve({} as PictureInPictureWindow))
    Object.defineProperty(HTMLVideoElement.prototype, 'requestPictureInPicture', {
      configurable: true,
      value: requestPictureInPicture,
    })
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'None', pictureArea: null }))
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')

    fireEvent.click(screen.getByRole('button', { name: 'Picture in picture' }))

    expect(requestPictureInPicture.mock.contexts[0]).toBe(video)
    expect(requestWindow).not.toHaveBeenCalled()
    frame.remove()
  })
})

describe('PlayerPage full screen on an iPhone', () => {
  // jsdom, like Safari on an iPhone, lets no element but the video itself go full screen.

  it('PlayerPage_fills_the_window_instead_of_the_phones_own_full_screen_when_it_crops_the_picture', async () => {
    // Arrange
    const meta = document.createElement('meta')
    meta.name = 'viewport'
    meta.content = 'width=device-width, initial-scale=1.0'
    document.head.append(meta)
    const webkitEnterFullscreen = vi.fn()
    Object.defineProperty(HTMLVideoElement.prototype, 'webkitEnterFullscreen', {
      configurable: true,
      value: webkitEnterFullscreen,
    })
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'Player', pictureArea: AREA }))
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')

    // Act
    fireEvent.click(screen.getByRole('button', { name: 'Full screen' }))

    // Assert — the stage covers the screen, under the notch too, and the bare video never went full screen.
    expect(webkitEnterFullscreen).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: 'Exit full screen' })).toBeInTheDocument()
    const stage = document.querySelector('.fixed.inset-0')
    expect(stage).toContainElement(video)
    expect(stage).toContainElement(screen.getByRole('heading', { level: 1 }))
    expect(meta.content).toBe('width=device-width, initial-scale=1.0, viewport-fit=cover')

    // Escape leaves it, and so does F, like full screen anywhere else.
    fireEvent.keyDown(window, { key: 'Escape' })
    expect(screen.getByRole('button', { name: 'Full screen' })).toBeInTheDocument()
    expect(document.querySelector('.fixed.inset-0')).toBeNull()
    expect(meta.content).toBe('width=device-width, initial-scale=1.0')
    fireEvent.keyDown(window, { key: 'f' })
    expect(screen.getByRole('button', { name: 'Exit full screen' })).toBeInTheDocument()
    fireEvent.keyDown(window, { key: 'f' })
    expect(screen.getByRole('button', { name: 'Full screen' })).toBeInTheDocument()
  })

  it('PlayerPage_uses_the_phones_own_full_screen_for_an_uncropped_picture_and_follows_it', async () => {
    const webkitEnterFullscreen = vi.fn()
    Object.defineProperty(HTMLVideoElement.prototype, 'webkitEnterFullscreen', {
      configurable: true,
      value: webkitEnterFullscreen,
    })
    vi.mocked(playbackApi.start).mockResolvedValue(aTicket({ pictureCrop: 'None', pictureArea: null }))
    renderWithProviders(<PlayerPage />)
    const video = await screen.findByLabelText('Video player')

    fireEvent.click(screen.getByRole('button', { name: 'Full screen' }))
    expect(webkitEnterFullscreen.mock.contexts[0]).toBe(video)

    act(() => {
      video.dispatchEvent(new Event('webkitbeginfullscreen'))
    })
    expect(screen.getByRole('button', { name: 'Exit full screen' })).toBeInTheDocument()
    act(() => {
      video.dispatchEvent(new Event('webkitendfullscreen'))
    })
    expect(screen.getByRole('button', { name: 'Full screen' })).toBeInTheDocument()
  })
})
