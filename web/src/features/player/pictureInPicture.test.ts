import { afterEach, describe, expect, it, vi } from 'vitest'
import { documentPictureInPicture, pictureInPictureMode } from './pictureInPicture'
import { narrowPictureCrop } from './pictureFrame'

const AREA = { left: 0, top: 0.1278, width: 1, height: 0.7435 }

afterEach(() => {
  Reflect.deleteProperty(window, 'documentPictureInPicture')
})

describe('pictureInPictureMode', () => {
  it('pictureInPictureMode_moves_a_cropped_picture_into_a_document_window_where_there_is_one', () => {
    expect(pictureInPictureMode(true, { document: true, video: true })).toBe('document')
  })

  it('pictureInPictureMode_sends_the_bare_video_where_no_window_can_carry_the_crop', () => {
    // Safari and Firefox: the browser's own window shows the frame whole.
    expect(pictureInPictureMode(true, { document: false, video: true })).toBe('video')
  })

  it('pictureInPictureMode_sends_an_uncropped_picture_the_plain_way', () => {
    expect(pictureInPictureMode(false, { document: true, video: true })).toBe('video')
    expect(pictureInPictureMode(false, { document: false, video: false })).toBeNull()
  })
})

describe('documentPictureInPicture', () => {
  it('documentPictureInPicture_is_only_an_object_that_can_open_a_window', () => {
    expect(documentPictureInPicture()).toBeNull()

    Object.defineProperty(window, 'documentPictureInPicture', { configurable: true, value: { requestWindow: 'no' } })
    expect(documentPictureInPicture()).toBeNull()

    const api = { requestWindow: vi.fn() }
    Object.defineProperty(window, 'documentPictureInPicture', { configurable: true, value: api })
    expect(documentPictureInPicture()).toBe(api)
  })
})

describe('narrowPictureCrop', () => {
  it('narrowPictureCrop_keeps_what_the_server_named_and_reads_an_older_ticket_by_its_area', () => {
    expect(narrowPictureCrop('Stream', AREA)).toBe('Stream')
    expect(narrowPictureCrop('Pending', null)).toBe('Pending')
    expect(narrowPictureCrop(undefined, AREA)).toBe('Player')
    expect(narrowPictureCrop(undefined, null)).toBe('None')
    expect(narrowPictureCrop('Everything', null)).toBe('None')
  })
})
