import { describe, expect, it } from 'vitest'
import { narrowPictureArea, pictureFrame } from './pictureFrame'

// A 2.39:1 film carried in a 16:9 frame: the picture is the middle 74% of the rows.
const SCOPE = { left: 0, top: 0.1278, width: 1, height: 0.7435 }

describe('pictureFrame', () => {
  it('pictureFrame_fits_the_picture_inside_the_bars_to_a_window_wider_than_16_9', () => {
    // Arrange — a maximised browser on a 1920x1080 screen leaves a 1920x917 window.
    const stage = { width: 1920, height: 917 }
    const stream = { width: 1920, height: 1080 }

    // Act
    const frame = pictureFrame(stage, stream, SCOPE)

    // Assert — the film takes the whole width; only what its own shape leaves is black.
    expect(frame?.box).toEqual({ width: 1920, height: 803 })
    expect(frame?.video).toEqual({ width: '100%', height: '134.499%', left: '0%', top: '-17.189%' })
  })

  it('pictureFrame_fits_by_height_when_the_window_is_narrower_than_the_picture', () => {
    const frame = pictureFrame({ width: 1000, height: 1000 }, { width: 3840, height: 2160 }, SCOPE)

    expect(frame?.box.width).toBe(1000)
    expect(frame?.box.height).toBe(418)
  })

  it('pictureFrame_answers_nothing_until_the_window_and_the_stream_have_a_size', () => {
    expect(pictureFrame({ width: 0, height: 917 }, { width: 1920, height: 1080 }, SCOPE)).toBeNull()
    expect(pictureFrame({ width: 1920, height: 917 }, { width: 0, height: 0 }, SCOPE)).toBeNull()
  })
})

describe('narrowPictureArea', () => {
  it('narrowPictureArea_keeps_an_area_inside_the_frame', () => {
    expect(narrowPictureArea(SCOPE)).toEqual(SCOPE)
  })

  it.each([
    ['nothing', null],
    ['the whole frame', { left: 0, top: 0, width: 1, height: 1 }],
    ['past the edge', { left: 0, top: 0.5, width: 1, height: 0.7 }],
    ['negative', { left: -0.1, top: 0.1, width: 1, height: 0.8 }],
    ['a sliver', { left: 0, top: 0.45, width: 1, height: 0.1 }],
    ['not a number', { left: 0, top: Number.NaN, width: 1, height: 0.7 }],
  ])('narrowPictureArea_shows_the_frame_whole_for_%s', (_label, area) => {
    expect(narrowPictureArea(area)).toBeNull()
  })
})
