import { describe, expect, it } from 'vitest'
import { codeText, failureText, formatDue } from './recovery'

describe('failureText', () => {
  it('uses the wording for a code it knows', () => {
    expect(failureText({ code: 'downloads.stalled', reason: 'raw server text' })).toBe('The download stopped moving')
  })

  it('falls back to the server sentence for a code it does not know, or none', () => {
    expect(failureText({ code: 'something.new', reason: 'It broke.' })).toBe('It broke.')
    expect(failureText({ code: null, reason: 'Old failure.' })).toBe('Old failure.')
  })
})

describe('codeText', () => {
  it('is null for a code that is not known', () => {
    expect(codeText('nope')).toBeNull()
    expect(codeText(null)).toBeNull()
    expect(codeText('import.storage_low')).toBe('The library disk has no room')
    expect(codeText('import.library_conflict')).toBe('The configured library is a folder Cinomni only reads')
    // An indexer that failed a search is described in words, not by its code.
    expect(codeText('discovery.indexer.test_timed_out')).toBe('It did not answer in time')
  })
})

describe('formatDue', () => {
  const now = Date.parse('2026-01-01T12:00:00Z')
  it('says when something is due, and does not promise an exact second', () => {
    expect(formatDue('2026-01-01T12:00:10Z', now)).toBe('any moment now')
    expect(formatDue('2026-01-01T11:00:00Z', now)).toBe('any moment now')
    expect(formatDue('2026-01-01T12:05:00Z', now)).toBe('in 5 min')
    expect(formatDue('2026-01-01T15:00:00Z', now)).toBe('in 3 h')
    expect(formatDue('2026-01-03T12:00:00Z', now)).toBe('in 2 d')
  })
})
