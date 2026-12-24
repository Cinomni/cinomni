import { describe, expect, it } from 'vitest'
import { episodeCodeOf, parseEpisodeList, scanReasonText } from './folderLabels'

describe('parseEpisodeList', () => {
  it('reads_numbers_and_ranges_into_a_sorted_distinct_list', () => {
    expect(parseEpisodeList('3, 1-2, 2')).toEqual([1, 2, 3])
  })

  it('refuses_text_a_reversed_range_and_nothing', () => {
    expect(parseEpisodeList('one')).toBeNull()
    expect(parseEpisodeList('4-2')).toBeNull()
    expect(parseEpisodeList(' , ')).toBeNull()
  })
})

describe('episodeCodeOf', () => {
  it('writes_a_range_for_a_file_that_holds_several_episodes', () => {
    expect(episodeCodeOf({ season: 1, episodes: [2, 3], airDate: null, absoluteNumbers: [] })).toBe('S01E02–E03')
  })

  it('has_no_code_for_a_film', () => {
    expect(episodeCodeOf({ season: null, episodes: [], airDate: null, absoluteNumbers: [] })).toBeNull()
  })
})

describe('scanReasonText', () => {
  it('prefers_the_detail_the_server_wrote', () => {
    expect(scanReasonText({ reason: 'scan_error', detail: 'Disk is full.' })).toBe('Disk is full.')
  })

  it('explains_an_unreachable_folder_as_changing_nothing', () => {
    expect(scanReasonText({ reason: 'root_unavailable', detail: null })).toMatch(/Nothing was changed/)
  })
})
