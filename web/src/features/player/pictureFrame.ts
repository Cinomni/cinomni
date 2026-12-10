import type { PictureArea, PictureCrop } from '@/api/types'

export interface Size {
  width: number
  height: number
}

/**
 * How to show only the picture inside bars a file carries: a box the size of that picture fitted into
 * the stage, and the video placed inside it (by percentages of the box) so the bars fall outside and are
 * clipped. `box` is in CSS pixels.
 */
export interface PictureFrame {
  box: Size
  video: { width: string; height: string; left: string; top: string }
}

/** Below this share of the frame an area is not a picture anyone cropped to on purpose. */
const MIN_SIDE = 0.3
/** Rounding on the wire (four decimals) may push an edge a hair past 1. */
const EPSILON = 0.0005

/**
 * The server's picture area, kept only when it is plainly one: finite fractions inside the frame, not a
 * sliver, and not the whole frame. Anything else shows the frame whole, which is never wrong, only boxed.
 */
export function narrowPictureArea(area: PictureArea | null | undefined): PictureArea | null {
  if (!area) return null
  const { left, top, width, height } = area
  const values = [left, top, width, height]
  if (!values.every((v) => Number.isFinite(v) && v >= 0 && v <= 1)) return null
  if (width < MIN_SIDE || height < MIN_SIDE) return null
  if (left + width > 1 + EPSILON || top + height > 1 + EPSILON) return null
  if (width >= 1 - EPSILON && height >= 1 - EPSILON) return null
  return area
}

const PICTURE_CROPS: readonly PictureCrop[] = ['None', 'Player', 'Stream', 'Pending']

/**
 * Where the server says the bars are taken away. A server from before it said so sent only the area,
 * which meant "the player crops to this"; anything unrecognised crops nothing.
 */
export function narrowPictureCrop(value: unknown, area: PictureArea | null | undefined): PictureCrop {
  return PICTURE_CROPS.find((crop) => crop === value) ?? (area ? 'Player' : 'None')
}

/**
 * Fits the picture inside the bars into the stage, the way `object-fit: contain` fits a whole frame.
 * Null until both the stage and the stream report a size: the player shows the frame whole meanwhile.
 */
export function pictureFrame(stage: Size, stream: Size, area: PictureArea): PictureFrame | null {
  if (stage.width <= 0 || stage.height <= 0 || stream.width <= 0 || stream.height <= 0) return null
  const aspect = (stream.width * area.width) / (stream.height * area.height)
  const width = Math.min(stage.width, stage.height * aspect)
  return {
    box: { width: Math.round(width), height: Math.round(width / aspect) },
    video: {
      width: percent(100 / area.width),
      height: percent(100 / area.height),
      left: percent((-area.left / area.width) * 100),
      top: percent((-area.top / area.height) * 100),
    },
  }
}

function percent(value: number): string {
  // Through Number so trailing zeros (and a negative zero) do not reach the style.
  return `${Number(value.toFixed(3)) || 0}%`
}
