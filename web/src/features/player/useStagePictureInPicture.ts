import { useEffect, useRef, useState, type RefObject } from 'react'
import type { PictureArea } from '@/api/types'
import {
  copyStyleSheets,
  documentPictureInPicture,
  pictureAspect,
  pictureInPictureMode,
  videoPictureInPicture,
  type DocumentPictureInPicture,
  type PictureInPictureSupport,
} from './pictureInPicture'
import { ownedByFocus } from './usePlayerKeys'

/** The width a Document Picture-in-Picture window opens at; its height follows the picture's shape. */
const DOCUMENT_WINDOW_WIDTH = 480

/** A Document Picture-in-Picture window holding the picture, and the node its own controls render into. */
export interface PictureInPictureWindow {
  window: Window
  controls: HTMLElement
}

interface StagePictureInPictureOptions {
  /** Where the picture lives in the page: it goes back here when the window closes. */
  slotRef: RefObject<HTMLElement | null>
  /** The picture itself (the video, its crop and the subtitles): the node that moves into the window. */
  hostRef: RefObject<HTMLElement | null>
  videoRef: RefObject<HTMLVideoElement | null>
  /** The picture the player crops to; null when it shows the frame whole. */
  area: PictureArea | null
  /** A key pressed while the window has focus, and not one the focused control takes for itself. */
  onKey: (event: KeyboardEvent) => void
}

export interface StagePictureInPicture {
  /** Whether this browser has any picture-in-picture at all. */
  available: boolean
  /** Whether the picture is in picture-in-picture now, either way. */
  active: boolean
  /** Set while the picture is in a Document Picture-in-Picture window. */
  documentWindow: PictureInPictureWindow | null
  toggle: () => void
}

/**
 * Picture-in-picture that keeps the player's crop where the browser allows it. The browser's own window
 * shows a bare `<video>`, whatever the page did to it, so a picture the player crops is moved instead
 * into a Document Picture-in-Picture window (the same element, so it keeps playing), where the page's
 * styles still apply. Where there is no such window (Safari, Firefox), the bare video goes, with its
 * bars; a stream the server converted is cropped in the stream itself and needs none of this.
 *
 * The moved node stays React's: its parent in the page renders nothing else, so React never inserts
 * next to it or removes it while it is away, and it is put back when the window closes, even after
 * the player itself has gone.
 */
export function useStagePictureInPicture({
  slotRef,
  hostRef,
  videoRef,
  area,
  onKey,
}: StagePictureInPictureOptions): StagePictureInPicture {
  const [support] = useState<PictureInPictureSupport>(() => ({
    document: documentPictureInPicture() !== null,
    video: videoPictureInPicture(),
  }))
  const [documentWindow, setDocumentWindow] = useState<PictureInPictureWindow | null>(null)
  const [videoInWindow, setVideoInWindow] = useState(false)
  const windowRef = useRef<Window | null>(null)
  const mountedRef = useRef(false)
  const keyRef = useRef(onKey)
  keyRef.current = onKey

  // Leaving the player takes its window down with it; a window that opens after that is closed at once.
  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
      windowRef.current?.close()
    }
  }, [])

  // The browser's own window announces itself only on the element.
  useEffect(() => {
    const video = videoRef.current
    if (!video) return
    const enter = () => setVideoInWindow(true)
    const leave = () => setVideoInWindow(false)
    video.addEventListener('enterpictureinpicture', enter)
    video.addEventListener('leavepictureinpicture', leave)
    return () => {
      video.removeEventListener('enterpictureinpicture', enter)
      video.removeEventListener('leavepictureinpicture', leave)
    }
  }, [videoRef])

  const openDocumentWindow = async (api: DocumentPictureInPicture, video: HTMLVideoElement) => {
    const width = Math.min(DOCUMENT_WINDOW_WIDTH, window.innerWidth)
    const pip = await api.requestWindow({ width, height: Math.round(width / pictureAspect(video, area)) })
    const host = hostRef.current
    const slot = slotRef.current
    if (!mountedRef.current || !host || !slot) {
      pip.close()
      return
    }

    copyStyleSheets(document, pip.document)
    const { body } = pip.document
    body.style.cssText = 'margin:0;background:#000;overflow:hidden'
    const picture = pip.document.createElement('div')
    picture.style.cssText = 'position:fixed;inset:0;display:flex'
    const controls = pip.document.createElement('div')
    body.append(picture, controls)
    picture.append(host)

    const onKeyDown = (event: KeyboardEvent) => {
      if (!ownedByFocus(event)) keyRef.current(event)
    }
    pip.addEventListener('keydown', onKeyDown)
    pip.addEventListener(
      'pagehide',
      () => {
        pip.removeEventListener('keydown', onKeyDown)
        slot.append(host)
        windowRef.current = null
        if (mountedRef.current) setDocumentWindow(null)
      },
      { once: true },
    )
    windowRef.current = pip
    setDocumentWindow({ window: pip, controls })
  }

  const toggle = () => {
    const video = videoRef.current
    if (!video) return
    if (windowRef.current) {
      windowRef.current.close()
      return
    }
    if (document.pictureInPictureElement) {
      void document.exitPictureInPicture().catch(() => undefined)
      return
    }

    const plain = () => {
      if (typeof video.requestPictureInPicture === 'function') void video.requestPictureInPicture().catch(() => undefined)
    }
    const mode = pictureInPictureMode(area !== null, support)
    const api = documentPictureInPicture()
    if (mode === 'document' && api) void openDocumentWindow(api, video).catch(plain)
    else if (mode === 'video') plain()
  }

  return {
    available: support.document || support.video,
    active: documentWindow !== null || videoInWindow,
    documentWindow,
    toggle,
  }
}
