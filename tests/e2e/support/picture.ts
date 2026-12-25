import type { Page } from '@playwright/test'
import { expect } from '@playwright/test'
import { PLACE, SLOTS, TRACKS } from './picture-subtitles'

/**
 * Reading what is on the screen: the film of the subtitle journeys (movie-disc.mkv, see make-fixtures.sh) has the
 * number of every frame written along its top edge, 16 black or white blocks from the lowest bit up, over a flat
 * picture. So one look at the pixels says which moment of the film is showing and what is drawn on it, and neither
 * the player's clock nor the server's plan is taken at its word.
 */
export const FRAMES_PER_SECOND = 24

export type TrackName = keyof typeof TRACKS

/** One look at the picture. */
export interface Shown {
  /** The moment of the film the frame is from, in seconds, read off the frame itself. */
  at: number
  /** The slots of the picture where each track's colour is. */
  slots: Record<TrackName, number[]>
  /** How much of the whole picture has each track's colour, as a share. */
  share: Record<TrackName, number>
  /** The words of a text subtitle on the page at that moment; empty when there are none. */
  words: string
}

/** What the page needs to read a frame: serialisable, because it is handed to the browser. */
const READING = {
  width: 320,
  height: 180,
  bits: 16,
  framesPerSecond: FRAMES_PER_SECOND,
  slots: SLOTS,
  middle: PLACE.top + PLACE.height / 2,
}

declare global {
  interface Window {
    readFrame?: (source: CanvasImageSource, box?: DOMRect) => Omit<Shown, 'words'>
  }
}

/** Puts the reader in the page (once per document), so that watching and looking read a frame the same way. */
async function install(page: Page): Promise<void> {
  await page.evaluate((reading) => {
    if (window.readFrame) return
    const canvas = document.createElement('canvas')
    canvas.width = reading.width
    canvas.height = reading.height
    const context = canvas.getContext('2d', { willReadFrequently: true })!
    window.readFrame = (source, box) => {
      if (box) context.drawImage(source, box.x, box.y, box.width, box.height, 0, 0, reading.width, reading.height)
      else context.drawImage(source, 0, 0, reading.width, reading.height)
      const { data } = context.getImageData(0, 0, reading.width, reading.height)
      const colourAt = (index: number) => {
        const [r, g, b] = [data[index * 4]!, data[index * 4 + 1]!, data[index * 4 + 2]!]
        if (r > 160 && b > 160 && g < 100) return 'disc'
        return g > 160 && r < 100 && b < 100 ? 'vob' : null
      }
      const pixel = (x: number, y: number) => Math.floor(y * reading.height) * reading.width + Math.floor(x * reading.width)
      let frame = 0
      // The strip of blocks is a ninth of the picture's height; it is read along its middle.
      for (let bit = 0; bit < reading.bits; bit++) {
        if (data[pixel((bit + 0.5) / reading.bits, 1 / 18) * 4]! > 128) frame |= 1 << bit
      }
      const slots: Record<'disc' | 'vob', number[]> = { disc: [], vob: [] }
      for (let slot = 0; slot < reading.slots; slot++) {
        const colour = colourAt(pixel((slot + 0.5) / reading.slots, reading.middle))
        if (colour) slots[colour].push(slot)
      }
      const share = { disc: 0, vob: 0 }
      const pixels = reading.width * reading.height
      for (let i = 0; i < pixels; i++) {
        const colour = colourAt(i)
        if (colour) share[colour] += 1 / pixels
      }
      return { at: frame / reading.framesPerSecond, slots, share }
    }
  }, READING)
}

/** The words over the picture: the app draws a text subtitle itself, in the one element that says it is no announcement. */
const WORDS = '[aria-live="off"]'

/** Watches the film play for so many of its seconds and says what every frame that reached the screen showed. */
export async function watch(page: Page, seconds: number): Promise<Shown[]> {
  await install(page)
  return page.locator('video').evaluate(
    (element, { seconds, words }) =>
      new Promise<Shown[]>((resolve, reject) => {
        const video = element as HTMLVideoElement
        const seen: Shown[] = []
        const giveUp = setTimeout(() => {
          const last = seen.at(-1)
          reject(new Error(`the picture stood still: ${seen.length} frames, the last from ${last?.at ?? 'nowhere'} s`))
        }, 45_000 + seconds * 2_000)
        const look = () => {
          seen.push({ ...window.readFrame!(video), words: document.querySelector<HTMLElement>(words)?.innerText.trim() ?? '' })
          if (seen.at(-1)!.at - seen[0]!.at < seconds) {
            video.requestVideoFrameCallback(look)
            return
          }
          clearTimeout(giveUp)
          resolve(seen)
        }
        video.requestVideoFrameCallback(look)
      }),
    { seconds, words: WORDS },
  )
}

/** The moment of the film whose frame is on the screen now, or null while there is none. */
export async function momentShown(page: Page): Promise<number | null> {
  await install(page)
  return page
    .locator('video')
    .evaluate((video: HTMLVideoElement) => (video.readyState >= 2 && !video.seeking ? window.readFrame!(video).at : null))
}

/** What a person sees: the same reading, of a screenshot of the page instead of the video element. */
export async function lookAtTheScreen(page: Page): Promise<Omit<Shown, 'words'>> {
  await install(page)
  const screenshot = (await page.screenshot()).toString('base64')
  return page.locator('video').evaluate(async (video, png) => {
    const image = await createImageBitmap(new Blob([Uint8Array.from(atob(png), (c) => c.charCodeAt(0))], { type: 'image/png' }))
    const box = video.getBoundingClientRect()
    const scale = image.width / window.innerWidth
    return window.readFrame!(image, new DOMRect(box.x * scale, box.y * scale, box.width * scale, box.height * scale))
  }, screenshot)
}

/** The pitch of what the player is playing, in Hz: the loudest frequency of the element's own sound. */
export async function pitchOf(page: Page): Promise<number> {
  let pitch = 0
  await expect
    .poll(
      async () => {
        pitch = await page.locator('video').evaluate(async (element) => {
          const video = element as HTMLVideoElement & { ears?: AnalyserNode }
          if (!video.ears) {
            const audio = new AudioContext()
            const ears = audio.createAnalyser()
            ears.fftSize = 8192
            // An element's sound can be taken once; from there it goes on to where it went before.
            audio.createMediaElementSource(video).connect(ears).connect(audio.destination)
            video.ears = ears
          }
          await (video.ears.context as AudioContext).resume()
          const levels = new Float32Array(video.ears.frequencyBinCount)
          video.ears.getFloatFrequencyData(levels)
          const loudest = levels.reduce((best, level, i) => (level > levels[best]! ? i : best), 0)
          return levels[loudest]! > -60 ? (loudest * video.ears.context.sampleRate) / video.ears.fftSize : 0
        })
        return pitch
      },
      { message: 'a sound from the player', timeout: 30_000 },
    )
    .toBeGreaterThan(0)
  return pitch
}
