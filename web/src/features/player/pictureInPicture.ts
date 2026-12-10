import type { PictureArea } from '@/api/types'

/**
 * The Document Picture-in-Picture API (Chromium): a small always-on-top window that holds any part of
 * the page, styled by the page's own CSS. Not in TypeScript's DOM library, so only what is used here.
 */
export interface DocumentPictureInPicture {
  requestWindow(options?: { width?: number; height?: number }): Promise<Window>
}

function isDocumentPictureInPicture(value: unknown): value is DocumentPictureInPicture {
  return typeof value === 'object' && value !== null && 'requestWindow' in value && typeof value.requestWindow === 'function'
}

/** The browser's Document Picture-in-Picture, or null where there is none (Safari, Firefox). */
export function documentPictureInPicture(): DocumentPictureInPicture | null {
  if (typeof window === 'undefined') return null
  const candidate: unknown = Reflect.get(window, 'documentPictureInPicture')
  return isDocumentPictureInPicture(candidate) ? candidate : null
}

/** Whether the browser offers the standard picture-in-picture of a single `<video>`. */
export function videoPictureInPicture(): boolean {
  return typeof document !== 'undefined' && document.pictureInPictureEnabled === true
}

export type PictureInPictureMode = 'document' | 'video'

export interface PictureInPictureSupport {
  document: boolean
  video: boolean
}

/**
 * How to put the picture in picture-in-picture. A picture the player crops needs the crop to come
 * along, which only a Document Picture-in-Picture window can carry: the stage itself goes there. Where
 * there is none (Safari, Firefox), the plain `<video>` goes, bars and all, since the browser's own window
 * cannot be styled; a stream the server converted is already cropped in the stream itself. A picture
 * with nothing to crop always takes the plain way, with the browser's own controls.
 */
export function pictureInPictureMode(cropped: boolean, support: PictureInPictureSupport): PictureInPictureMode | null {
  if (cropped && support.document) return 'document'
  if (support.video) return 'video'
  return support.document ? 'document' : null
}

/**
 * Copies the page's stylesheets into another document, so markup moved there looks as it does here.
 * A sheet whose rules cannot be read (another origin) is linked by its address instead.
 */
export function copyStyleSheets(from: Document, to: Document): void {
  for (const sheet of Array.from(from.styleSheets)) {
    try {
      const style = to.createElement('style')
      style.textContent = Array.from(sheet.cssRules, (rule) => rule.cssText).join('\n')
      to.head.append(style)
    } catch {
      if (!sheet.href) continue
      const link = to.createElement('link')
      link.rel = 'stylesheet'
      link.href = sheet.href
      to.head.append(link)
    }
  }
  to.documentElement.className = from.documentElement.className
}

/** The picture's own shape: the stream's, narrowed to the area inside the bars. */
export function pictureAspect(video: HTMLVideoElement, area: PictureArea | null): number {
  const width = video.videoWidth * (area?.width ?? 1)
  const height = video.videoHeight * (area?.height ?? 1)
  return width > 0 && height > 0 ? width / height : 16 / 9
}
