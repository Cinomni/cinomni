import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { catalogApi, monitoringApi } from '@/api/endpoints'
import type { CalendarEntry } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { CalendarPage } from './CalendarPage'

vi.mock('@/api/endpoints', () => ({
  monitoringApi: { calendar: vi.fn() },
  catalogApi: { list: vi.fn() },
}))

function entry(overrides: Partial<CalendarEntry> = {}): CalendarEntry {
  return {
    id: 'target-1',
    workId: 'work-1',
    workTitle: 'The Wire',
    kind: 'Episode',
    seasonNumber: 1,
    episodeNumber: 1,
    title: 'The Target',
    airDate: '2026-09-22',
    airDateTime: null,
    monitored: true,
    isMissing: true,
    posterSmallUrl: null,
    ...overrides,
  }
}

describe('CalendarPage', () => {
  it('CalendarPage_groups_an_airing_under_its_published_date', async () => {
    vi.mocked(monitoringApi.calendar).mockResolvedValue([entry()])

    renderWithProviders(<CalendarPage />)

    expect(await screen.findByText('The Wire')).toBeInTheDocument()
    expect(screen.getByText(/S01E01/)).toBeInTheDocument()
    expect(screen.getByText('Missing')).toBeInTheDocument()
  })

  it('CalendarPage_draws_each_airing_from_its_own_entry_without_reading_the_library', async () => {
    vi.mocked(monitoringApi.calendar).mockResolvedValue([
      entry({ workId: 'work-1', posterSmallUrl: '/wire.jpg' }),
      entry({ id: 'target-2', workId: 'work-2', workTitle: 'Severance' }),
    ])

    renderWithProviders(<CalendarPage />)

    const wire = await screen.findByRole('link', { name: /The Wire/ })
    expect(wire).toHaveAttribute('href', '/series/work-1')
    expect(wire.querySelector('img')).toHaveAttribute('src', '/wire.jpg')
    // Without a poster the title stands in for it, as on every other tile.
    expect(screen.getByRole('link', { name: /Severance/ }).querySelector('[data-title="Severance"]')).toBeInTheDocument()
    expect(monitoringApi.calendar).toHaveBeenCalledWith()
    expect(catalogApi.list).not.toHaveBeenCalled()
  })

  it('CalendarPage_says_when_nothing_is_airing', async () => {
    vi.mocked(monitoringApi.calendar).mockResolvedValue([])

    renderWithProviders(<CalendarPage />)

    expect(await screen.findByText('Nothing airing')).toBeInTheDocument()
  })
})
