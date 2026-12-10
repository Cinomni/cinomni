import { useEffect, useState, type RefObject } from 'react'

interface IosVideo extends HTMLVideoElement {
  webkitEnterFullscreen?: () => void
}

interface StageFullscreenOptions {
  containerRef: RefObject<HTMLElement | null>
  videoRef: RefObject<HTMLVideoElement | null>
  /** Whether the player crops the picture itself, which a browser's own video full screen would undo. */
  cropped: boolean
}

export interface StageFullscreen {
  /** The stage fills the screen: the browser's full screen, a phone's own video full screen, or the whole window. */
  fullscreen: boolean
  /** The stage fills the window in the page instead of the browser's full screen (see {@link useStageFullscreen}). */
  fullWindow: boolean
  toggle: () => void
  exitFullWindow: () => void
}

/**
 * Full screen for the stage. Where an element may go full screen, the whole stage does, so the crop,
 * the subtitles and the controls come along. Safari on an iPhone only lets the video element itself go
 * full screen, with its own controls and none of the page's styling, so a picture the player crops
 * would show its bars again there: that one fills the window in the page instead, reaching under the
 * notch and the home indicator while the controls keep clear of them. An uncropped picture still takes
 * the phone's own full screen, and its state is followed so the button says the right thing.
 */
export function useStageFullscreen({ containerRef, videoRef, cropped }: StageFullscreenOptions): StageFullscreen {
  const [browserFullscreen, setBrowserFullscreen] = useState(false)
  const [fullWindow, setFullWindow] = useState(false)

  useEffect(() => {
    const onChange = () => setBrowserFullscreen(document.fullscreenElement === containerRef.current)
    document.addEventListener('fullscreenchange', onChange)
    return () => document.removeEventListener('fullscreenchange', onChange)
  }, [containerRef])

  // The phone's own video full screen announces itself only on the element.
  useEffect(() => {
    const video = videoRef.current
    if (!video) return
    const begin = () => setBrowserFullscreen(true)
    const end = () => setBrowserFullscreen(false)
    video.addEventListener('webkitbeginfullscreen', begin)
    video.addEventListener('webkitendfullscreen', end)
    return () => {
      video.removeEventListener('webkitbeginfullscreen', begin)
      video.removeEventListener('webkitendfullscreen', end)
    }
  }, [videoRef])

  // Without `viewport-fit=cover` a phone keeps the page out of the screen's rounded corners and notch,
  // and the safe-area insets the controls keep clear of are all zero.
  useEffect(() => {
    if (!fullWindow) return
    const meta = document.querySelector<HTMLMetaElement>('meta[name="viewport"]')
    if (!meta || meta.content.includes('viewport-fit')) return
    const original = meta.content
    meta.content = `${original}, viewport-fit=cover`
    return () => {
      meta.content = original
    }
  }, [fullWindow])

  const toggle = () => {
    if (fullWindow) {
      setFullWindow(false)
      return
    }
    if (document.fullscreenElement) {
      void document.exitFullscreen().catch(() => undefined)
      return
    }
    const container = containerRef.current
    if (container && typeof container.requestFullscreen === 'function') {
      void container.requestFullscreen().catch(() => undefined)
      return
    }
    if (cropped) {
      setFullWindow(true)
      return
    }
    const video: IosVideo | null = videoRef.current
    video?.webkitEnterFullscreen?.()
  }

  return {
    fullscreen: browserFullscreen || fullWindow,
    fullWindow,
    toggle,
    exitFullWindow: () => setFullWindow(false),
  }
}
