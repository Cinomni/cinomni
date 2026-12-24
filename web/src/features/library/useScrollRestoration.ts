import { useEffect, useRef } from 'react'
import { useLocation, useNavigationType } from 'react-router'

/** More than this many pages are not loaded just to get back to where a viewer was. */
const MAX_PAGES_TO_RESTORE = 20

interface Saved {
  y: number
  pages: number
}

const keyFor = (locationKey: string) => `cinomni.scroll.${locationKey}`

function read(locationKey: string): Saved | null {
  try {
    const raw = sessionStorage.getItem(keyFor(locationKey))
    const parsed: unknown = raw ? JSON.parse(raw) : null
    if (parsed && typeof parsed === 'object' && 'y' in parsed && 'pages' in parsed) {
      const { y, pages } = parsed
      if (typeof y === 'number' && typeof pages === 'number') return { y, pages }
    }
  } catch {
    // Blocked or damaged storage only costs the position.
  }
  return null
}

/**
 * Remembers how far down a list the viewer was and brings them back to it when they return by Back,
 * Forward or a reload — loading as many pages as they had open first, so the place exists again. A fresh
 * visit starts at the top. Kept per history entry, so two visits to the same address do not share a place.
 */
export function useScrollRestoration({
  ready,
  loadedPages,
  hasMore,
  loading,
  loadMore,
}: {
  /** There is something on the page to scroll through. */
  ready: boolean
  loadedPages: number
  hasMore: boolean
  loading: boolean
  loadMore: () => void
}) {
  const { key } = useLocation()
  const navigationType = useNavigationType()
  const restored = useRef(navigationType !== 'POP')
  const pagesRef = useRef(loadedPages)
  pagesRef.current = loadedPages

  useEffect(() => {
    if (restored.current || !ready) return
    const saved = read(key)
    if (!saved) {
      restored.current = true
      return
    }
    const wanted = Math.min(saved.pages, MAX_PAGES_TO_RESTORE)
    if (loadedPages < wanted && hasMore) {
      if (!loading) loadMore()
      return
    }
    restored.current = true
    window.scrollTo(0, saved.y)
  }, [key, ready, loadedPages, hasMore, loading, loadMore])

  useEffect(() => {
    let frame = 0
    const save = () => {
      frame = 0
      // Before the old place is back, the page is at the top: that is not where the viewer was.
      if (!restored.current) return
      try {
        sessionStorage.setItem(keyFor(key), JSON.stringify({ y: window.scrollY, pages: pagesRef.current }))
      } catch {
        // See above.
      }
    }
    const onScroll = () => {
      if (frame === 0) frame = window.requestAnimationFrame(save)
    }
    window.addEventListener('scroll', onScroll, { passive: true })
    return () => {
      window.removeEventListener('scroll', onScroll)
      window.cancelAnimationFrame(frame)
    }
  }, [key])
}
