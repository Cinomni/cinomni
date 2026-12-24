import { describe, expect, it } from 'vitest'
import type { ContinueWatchingItem } from '@/api/types'
import { aWork } from '@/test/factories'
import { continueWatching, pickFeatured, progressFraction } from './useHomeData'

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
    ...overrides,
  }
}

describe('continueWatching', () => {
  it('continueWatching_keeps_the_servers_tiles_and_their_order_and_names_each_work', () => {
    const works = [aWork({ id: 'w1', title: 'Arrival' }), aWork({ id: 'w2', kind: 'Series', title: 'Dark' })]
    const tiles = [
      aTile({ assetId: 'a2', workId: 'w2', seasonNumber: 2, episodeNumber: 4, isNextUp: true }),
      aTile({ assetId: 'a1', workId: 'w1', positionTicks: 5_000, durationTicks: 10_000 }),
    ]

    const items = continueWatching(works, tiles)

    expect(items.map((item) => [item.work.title, item.assetId, item.isNextUp])).toEqual([
      ['Dark', 'a2', true],
      ['Arrival', 'a1', false],
    ])
    expect(items[0]).toMatchObject({ seasonNumber: 2, episodeNumber: 4 })
    expect(items[1]).toMatchObject({ positionTicks: 5_000, durationTicks: 10_000 })
  })

  it('skips a tile whose work it cannot name', () => {
    const items = continueWatching([aWork({ id: 'w1' })], [aTile({ assetId: 'a1', workId: 'hidden' })])

    expect(items).toEqual([])
  })
})

describe('progressFraction', () => {
  it('is the share watched, capped at the end, and unknown without a runtime', () => {
    expect(progressFraction({ positionTicks: 250, durationTicks: 1_000 })).toBe(0.25)
    expect(progressFraction({ positionTicks: 1_200, durationTicks: 1_000 })).toBe(1)
    expect(progressFraction({ positionTicks: 250, durationTicks: 0 })).toBeNull()
  })
})

describe('pickFeatured', () => {
  it('pickFeatured_prefers_the_newest_watchable_title_with_a_backdrop', () => {
    // UUIDv7-style ids: a later id is a later addition.
    const works = [
      aWork({ id: '0190-a', title: 'Old and ready', hasAsset: true, backdropUrl: '/b1' }),
      aWork({ id: '0190-c', title: 'New, not downloaded', hasAsset: false, backdropUrl: '/b3' }),
      aWork({ id: '0190-b', title: 'Newer and ready', hasAsset: true, backdropUrl: '/b2' }),
    ]

    expect(pickFeatured(works)?.title).toBe('Newer and ready')
  })

  it('falls back to any backdrop, then to the newest title, then to nothing', () => {
    expect(pickFeatured([aWork({ id: '1', backdropUrl: '/b' }), aWork({ id: '2' })])?.id).toBe('1')
    expect(pickFeatured([aWork({ id: '1' }), aWork({ id: '2' })])?.id).toBe('2')
    expect(pickFeatured([])).toBeNull()
  })
})
