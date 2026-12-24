import { describe, expect, it } from 'vitest'
import type { ContinueWatchingItem, ContinueWatchingWork } from '@/api/types'
import { continueWatching, progressFraction } from './useHomeData'

const arrival: ContinueWatchingWork = { kind: 'Movie', title: 'Arrival', posterSmallUrl: null, backdropSmallUrl: null }
const dark: ContinueWatchingWork = { kind: 'Series', title: 'Dark', posterSmallUrl: null, backdropSmallUrl: null }

function aTile(overrides: Partial<ContinueWatchingItem> & Pick<ContinueWatchingItem, 'assetId' | 'workId'>): ContinueWatchingItem {
  return {
    unitId: 'unit',
    seasonNumber: null,
    episodeNumber: null,
    episodeTitle: null,
    positionTicks: 0,
    durationTicks: 0,
    isNextUp: false,
    updatedAt: '2026-09-20T21:00:00Z',
    work: arrival,
    ...overrides,
  }
}

describe('continueWatching', () => {
  it('continueWatching_keeps_the_servers_tiles_and_their_order_and_names_each_work', () => {
    const tiles = [
      aTile({ assetId: 'a2', workId: 'w2', work: dark, seasonNumber: 2, episodeNumber: 4, isNextUp: true }),
      aTile({ assetId: 'a1', workId: 'w1', positionTicks: 5_000, durationTicks: 10_000 }),
    ]

    const items = continueWatching(tiles)

    expect(items.map((item) => [item.work.id, item.work.title, item.assetId, item.isNextUp])).toEqual([
      ['w2', 'Dark', 'a2', true],
      ['w1', 'Arrival', 'a1', false],
    ])
    expect(items[0]).toMatchObject({ seasonNumber: 2, episodeNumber: 4 })
    expect(items[1]).toMatchObject({ positionTicks: 5_000, durationTicks: 10_000 })
  })

  it('shows a title once', () => {
    const items = continueWatching([aTile({ assetId: 'a1', workId: 'w1' }), aTile({ assetId: 'a2', workId: 'w1' })])

    expect(items.map((item) => item.assetId)).toEqual(['a1'])
  })
})

describe('progressFraction', () => {
  it('is the share watched, capped at the end, and unknown without a runtime', () => {
    expect(progressFraction({ positionTicks: 250, durationTicks: 1_000 })).toBe(0.25)
    expect(progressFraction({ positionTicks: 1_200, durationTicks: 1_000 })).toBe(1)
    expect(progressFraction({ positionTicks: 250, durationTicks: 0 })).toBeNull()
  })
})
