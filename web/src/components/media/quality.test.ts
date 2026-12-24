import { describe, expect, it } from 'vitest'
import type { MediaStream } from '@/api/types'
import { summarizeStreams } from './quality'

const stream = (fields: Partial<MediaStream>): MediaStream =>
  ({
    streamIndex: 0,
    type: 'Audio',
    codec: 'aac',
    language: null,
    width: null,
    height: null,
    channels: 2,
    videoRangeType: null,
    isDefault: true,
    isForced: false,
    isExternal: false,
    ...fields,
  }) as MediaStream

describe('summarizeStreams', () => {
  it('names the languages a file states', () => {
    const summary = summarizeStreams([
      stream({ language: 'spa' }),
      stream({ streamIndex: 1, type: 'Subtitle', codec: 'subrip', language: 'eng', channels: null }),
    ])

    expect(summary.audio).toBe('Spanish · AAC · Stereo')
    expect(summary.subtitles).toEqual(['English'])
  })

  // The runtime's own name for it is "root", which says nothing to anybody.
  it('leaves out a language the file marks as undetermined', () => {
    const summary = summarizeStreams([
      stream({ language: 'und' }),
      stream({ streamIndex: 1, type: 'Subtitle', codec: 'subrip', language: 'und', channels: null }),
    ])

    expect(summary.audio).toBe('AAC · Stereo')
    expect(summary.subtitles).toEqual([])
  })

  it('names the languages of the other audio tracks once each, and not the main one again', () => {
    const summary = summarizeStreams([
      stream({ language: 'eng' }),
      stream({ streamIndex: 1, language: 'spa', isDefault: false }),
      stream({ streamIndex: 2, language: 'eng', isDefault: false }),
      stream({ streamIndex: 3, language: 'spa', isDefault: false }),
    ])

    expect(summary.audio).toBe('English · AAC · Stereo')
    expect(summary.otherAudio).toEqual(['Spanish'])
  })
})
