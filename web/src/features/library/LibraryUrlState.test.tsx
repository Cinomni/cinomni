import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClientProvider } from '@tanstack/react-query'
import { Link, MemoryRouter, Route, Routes, useLocation, useNavigationType } from 'react-router'
import { catalogApi, playbackApi } from '@/api/endpoints'
import type { Work, WorkFacets, WorkPage } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { aCurrentUser, aWork, anAuthContext } from '@/test/factories'
import { testQueryClient } from '@/test/render'
import { LibraryPage } from './LibraryPage'
import { LIBRARY_PAGE_SIZE } from './useLibraryPages'

vi.mock('@/api/endpoints', () => ({
  catalogApi: { page: vi.fn(), facets: vi.fn(), collections: vi.fn() },
  playbackApi: { watchStates: vi.fn() },
}))
vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))

function aPage(items: Work[], total = items.length, offset = 0): WorkPage {
  return { items, total, offset, limit: LIBRARY_PAGE_SIZE }
}

const facets: WorkFacets = { movies: 2, series: 1, genres: [{ genre: 'Drama', count: 2 }] }

let where = ''
let how = ''
function Probe() {
  const location = useLocation()
  where = location.pathname + location.search
  how = useNavigationType()
  return null
}

function renderLibrary(url: string) {
  return render(
    <QueryClientProvider client={testQueryClient()}>
      <MemoryRouter initialEntries={[url]}>
        <Probe />
        <Link to="/library?q=zeta">Elsewhere</Link>
        <Routes>
          <Route path="/library" element={<LibraryPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

beforeEach(() => {
  vi.mocked(useAuth).mockReturnValue(anAuthContext(aCurrentUser({ isAdministrator: true, role: 'Administrator' })))
  vi.mocked(catalogApi.collections).mockResolvedValue([])
  vi.mocked(catalogApi.facets).mockResolvedValue(facets)
  vi.mocked(catalogApi.page).mockResolvedValue(aPage([aWork({ id: 'w1', title: 'Alpha' })]))
  vi.mocked(playbackApi.watchStates).mockResolvedValue([])
  sessionStorage.clear()
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('the library keeps its view in the address', () => {
  it('opens on the filters, the search and the sort the address carries', async () => {
    renderLibrary('/library?q=ala&availability=partial&genre=Drama&sort=year&collection=c1')

    await waitFor(() => expect(catalogApi.page).toHaveBeenCalled())
    expect(vi.mocked(catalogApi.page).mock.calls[0]?.[0]).toEqual({
      collectionId: 'c1',
      q: 'ala',
      availability: 'Partial',
      genre: 'Drama',
      sort: 'Year',
    })
    expect(await screen.findByRole('searchbox', { name: 'Filter by title' })).toHaveValue('ala')
    expect(screen.getByLabelText('Sort by')).toHaveValue('year')
  })

  it('writes a change into the address, replacing the entry instead of adding one', async () => {
    const user = userEvent.setup()
    renderLibrary('/library')
    await screen.findByText('Alpha')

    await user.selectOptions(screen.getByLabelText('Sort by'), 'year')

    expect(where).toBe('/library?sort=year')
    expect(how).toBe('REPLACE')
  })

  it('leaves the defaults out of the address', async () => {
    const user = userEvent.setup()
    renderLibrary('/library?sort=year')
    await screen.findByText('Alpha')

    await user.selectOptions(screen.getByLabelText('Sort by'), 'title')

    expect(where).toBe('/library')
  })

  it('writes the search once typing pauses, not on every key', async () => {
    const user = userEvent.setup()
    renderLibrary('/library')
    await screen.findByText('Alpha')

    await user.type(screen.getByRole('searchbox', { name: 'Filter by title' }), 'zet')
    expect(where).toBe('/library')

    await waitFor(() => expect(where).toBe('/library?q=zet'))
    await waitFor(() => expect(vi.mocked(catalogApi.page).mock.lastCall?.[0].q).toBe('zet'))
  })

  it('shows what the address says when it changes under the field, as Back does', async () => {
    const user = userEvent.setup()
    renderLibrary('/library?q=ala')
    await screen.findByText('Alpha')

    await user.click(screen.getByRole('link', { name: 'Elsewhere' }))

    await waitFor(() => expect(screen.getByRole('searchbox', { name: 'Filter by title' })).toHaveValue('zeta'))
    expect(vi.mocked(catalogApi.page).mock.lastCall?.[0].q).toBe('zeta')
  })

  it('goes back to where the viewer was scrolled, opening the pages they had open', async () => {
    const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)
    sessionStorage.setItem('cinomni.scroll.default', JSON.stringify({ y: 1400, pages: 2 }))
    vi.mocked(catalogApi.page)
      .mockResolvedValueOnce(aPage([aWork({ id: 'w1', title: 'Alpha' })], 2, 0))
      .mockResolvedValueOnce(aPage([aWork({ id: 'w2', title: 'Beta' })], 2, 1))

    renderLibrary('/library')

    await waitFor(() => expect(scrollTo).toHaveBeenCalledWith(0, 1400))
    expect(catalogApi.page).toHaveBeenCalledTimes(2)
    expect(screen.getByText('Beta')).toBeInTheDocument()
  })

  it('starts at the top when nothing was remembered', async () => {
    const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)

    renderLibrary('/library')
    await screen.findByText('Alpha')

    expect(scrollTo).not.toHaveBeenCalled()
  })
})

describe('the badge on a film', () => {
  it('ticks a finished film and draws the edge on one part way, asking once for the whole page', async () => {
    vi.mocked(catalogApi.page).mockResolvedValue(
      aPage([
        aWork({ id: 'w1', title: 'Alpha', hasAsset: true }),
        aWork({ id: 'w2', title: 'Beta', hasAsset: true }),
        aWork({ id: 'w3', title: 'Gamma', kind: 'Series', hasAsset: true }),
      ]),
    )
    vi.mocked(playbackApi.watchStates).mockResolvedValue([
      { workId: 'w1', assetId: 'a1', played: true, resumable: false, positionTicks: 0, durationTicks: 100 },
      { workId: 'w2', assetId: 'a2', played: false, resumable: true, positionTicks: 25, durationTicks: 100 },
    ])

    renderLibrary('/library')

    expect(await screen.findByRole('progressbar', { name: 'Beta progress' })).toHaveAttribute('aria-valuenow', '25')
    expect(screen.getByText(/watched/)).toBeInTheDocument()
    expect(playbackApi.watchStates).toHaveBeenCalledTimes(1)
    expect(vi.mocked(playbackApi.watchStates).mock.calls[0]?.[0]).toEqual(['w1', 'w2'])
  })
})
