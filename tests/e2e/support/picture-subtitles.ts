import { writeFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/**
 * The picture subtitles of the journeys: when each cue is on the screen and where, and the program that writes
 * them. FFmpeg reads Presentation Graphics (.sup, what a Blu-ray disc carries) and has no encoder for it, so
 * the stream is written here, by hand, from this table and nothing else; FFmpeg then makes the VobSub one from
 * it with its own encoder. The journey reads the same table, so what it expects is what was written.
 *
 * What is drawn is original and made to be measured, not read: a cue is one flat block of colour with a dark
 * frame and a transparent margin, in a slot of its own along the bottom of the picture. Which slot is lit says
 * which cue is showing; its place and size say whether it was drawn where it belongs.
 *
 * Usage: node --experimental-strip-types picture-subtitles.ts <track> <canvas width> <canvas height> <out.sup>
 */

type Rgb = readonly [red: number, green: number, blue: number]

export interface PictureTrack {
  colour: Rgb
  /** When the first cue appears, in seconds. Then one every `EVERY` seconds, each for `LASTS`. */
  firstAt: number
}

const EVERY = 6
const LASTS = 3
const CUES = 9
export const SLOTS = 5

/** Two tracks, told apart by colour and never on the screen at the same time: one begins when the other ends. */
export const TRACKS = {
  disc: { colour: [255, 0, 255], firstAt: 2 },
  vob: { colour: [0, 255, 0], firstAt: 5 },
} as const satisfies Record<string, PictureTrack>

/** Where a cue's block is, as shares of the picture: its slot is centred in a fifth of the width. */
export const PLACE = { top: 0.84, height: 0.1, width: 0.16 }

/** The cues of a track, in seconds of the film. */
export const cuesOf = (track: PictureTrack) =>
  Array.from({ length: CUES }, (_, i) => ({ start: track.firstAt + i * EVERY, end: track.firstAt + i * EVERY + LASTS, slot: i % SLOTS }))

/** The slot lit at a moment of the film, or null between two cues. */
export const slotAt = (track: PictureTrack, seconds: number): number | null =>
  cuesOf(track).find((cue) => seconds >= cue.start && seconds < cue.end)?.slot ?? null

// The format, as far as it is used here. A stream is a run of segments, each with the letters "PG", the time it
// is shown and the time it is decoded (32 bits each, in 1/90000 s), a type, a length and its body, every number
// big-endian. A cue is a "display set" of five segments (composition, window, palette, picture, end), and it
// leaves the screen with a set that composes nothing. A picture is runs of palette entries, line by line.
const SEGMENT = { palette: 0x14, picture: 0x15, composition: 0x16, window: 0x17, end: 0x80 }
const CLOCK = 90_000
const NEW_EPOCH = 0x80
const NORMAL = 0x00
/** Palette entries. Entry 0 stays transparent. */
const MARGIN = 0
const BLOCK = 1
const FRAME = 2

interface Box {
  x: number
  y: number
  width: number
  height: number
}

const bytes = (...values: number[]) => Buffer.from(values)
const two = (...values: number[]) => bytes(...values.flatMap((value) => [(value >> 8) & 0xff, value & 0xff]))

function segment(type: number, seconds: number, ...parts: Buffer[]): Buffer {
  const time = Buffer.alloc(4)
  time.writeUInt32BE(Math.round(seconds * CLOCK))
  const body = Buffer.concat(parts)
  return Buffer.concat([Buffer.from('PG'), time, time, bytes(type), two(body.length), body])
}

/** A colour as the palette holds it: BT.709 in the limited range, in the order Y, Cr, Cb, then how opaque it is. */
function paletteEntry(id: number, [r, g, b]: Rgb, alpha: number): Buffer {
  const luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
  const y = 16 + (luma * 219) / 255
  const cr = 128 + (((r - luma) / 1.5748) * 224) / 255
  const cb = 128 + (((b - luma) / 1.8556) * 224) / 255
  return bytes(id, Math.round(y), Math.round(cr), Math.round(cb), alpha)
}

/** A run of one palette entry: a zero, the length in 6 or 14 bits, and the entry unless it is entry 0. */
function run(entry: number, length: number): Buffer {
  const flag = entry === 0 ? 0 : 0x80
  const size = length < 64 ? bytes(0, flag | length) : bytes(0, flag | 0x40 | (length >> 8), length & 0xff)
  return entry === 0 ? size : Buffer.concat([size, bytes(entry)])
}

/** The block: a transparent margin, a dark frame, and the colour inside it. */
function drawBlock({ width, height }: Box): Buffer {
  const edge = Math.max(4, Math.round(height * 0.08))
  const lines = Array.from({ length: height }, (_, y) => {
    const fromEdge = Math.min(y, height - 1 - y)
    const middle =
      fromEdge < 2 * edge
        ? [run(FRAME, width - 2 * edge)]
        : [run(FRAME, edge), run(BLOCK, width - 4 * edge), run(FRAME, edge)]
    const line = fromEdge < edge ? [run(MARGIN, width)] : [run(MARGIN, edge), ...middle, run(MARGIN, edge)]
    return Buffer.concat([...line, bytes(0, 0)])
  })
  return Buffer.concat(lines)
}

function writeTrack(track: PictureTrack, width: number, height: number): Buffer {
  const even = (value: number) => Math.round(value / 2) * 2
  const composition = (seconds: number, number: number, state: number, objects: Buffer) =>
    segment(SEGMENT.composition, seconds, two(width, height), bytes(0x10), two(number), bytes(state, 0, 0), objects)
  const sets = cuesOf(track).flatMap(({ start, end, slot }, i) => {
    const box: Box = {
      x: even(width * ((slot + 0.5) / SLOTS - PLACE.width / 2)),
      y: even(height * PLACE.top),
      width: even(width * PLACE.width),
      height: even(height * PLACE.height),
    }
    const window = bytes(1, 0)
    const at = two(box.x, box.y, box.width, box.height)
    const picture = drawBlock(box)
    const length = picture.length + 4 // the size of the picture counts
    return [
      composition(start, 2 * i, NEW_EPOCH, Buffer.concat([bytes(1), two(0), bytes(0, 0), two(box.x, box.y)])),
      segment(SEGMENT.window, start, window, at),
      segment(
        SEGMENT.palette, start, bytes(0, 0),
        paletteEntry(MARGIN, [0, 0, 0], 0), paletteEntry(BLOCK, track.colour, 255), paletteEntry(FRAME, [0, 0, 0], 255),
      ),
      // 0xC0: the first piece of the picture and the last.
      segment(SEGMENT.picture, start, two(0), bytes(0, 0xc0), bytes(length >> 16), two(length & 0xffff, box.width, box.height), picture),
      segment(SEGMENT.end, start),
      composition(end, 2 * i + 1, NORMAL, bytes(0)),
      segment(SEGMENT.window, end, window, at),
      segment(SEGMENT.end, end),
    ]
  })
  return Buffer.concat(sets)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [name, width, height, out] = process.argv.slice(2)
  const track = TRACKS[name as keyof typeof TRACKS]
  if (!track || !out) {
    console.error(`Usage: picture-subtitles.ts <${Object.keys(TRACKS).join('|')}> <canvas width> <canvas height> <out.sup>`)
    process.exit(2)
  }
  writeFileSync(out, writeTrack(track, Number(width), Number(height)))
}
