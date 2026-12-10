import { useEffect, useState, type RefObject } from 'react'
import type { PictureArea } from '@/api/types'
import { pictureFrame, type PictureFrame, type Size } from './pictureFrame'

const NO_SIZE: Size = { width: 0, height: 0 }

/**
 * The frame that crops a stream to the picture inside its bars, kept fitted to the stage as either
 * changes size: the window resizing or going full screen, and a quality switch changing the stream's
 * own size mid-play. Null without an area, and until both sizes are known.
 */
export function usePictureFrame(
  stageRef: RefObject<HTMLElement | null>,
  videoRef: RefObject<HTMLVideoElement | null>,
  area: PictureArea | null,
): PictureFrame | null {
  const [stage, setStage] = useState<Size>(NO_SIZE)
  const [stream, setStream] = useState<Size>(NO_SIZE)

  useEffect(() => {
    const element = stageRef.current
    if (!area || !element) return
    const measure = () => {
      const rect = element.getBoundingClientRect()
      setStage({ width: rect.width, height: rect.height })
    }
    measure()
    if (typeof ResizeObserver === 'undefined') {
      window.addEventListener('resize', measure)
      return () => window.removeEventListener('resize', measure)
    }
    const observer = new ResizeObserver(([entry]) => {
      if (entry) setStage({ width: entry.contentRect.width, height: entry.contentRect.height })
    })
    observer.observe(element)
    return () => observer.disconnect()
  }, [area, stageRef])

  useEffect(() => {
    const element = videoRef.current
    if (!area || !element) return
    const read = () => setStream({ width: element.videoWidth, height: element.videoHeight })
    read()
    element.addEventListener('loadedmetadata', read)
    element.addEventListener('resize', read)
    return () => {
      element.removeEventListener('loadedmetadata', read)
      element.removeEventListener('resize', read)
    }
  }, [area, videoRef])

  return area ? pictureFrame(stage, stream, area) : null
}
