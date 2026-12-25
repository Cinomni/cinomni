import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { useLocation } from 'react-router'
import { catalogApi } from '@/api/endpoints'
import type { Work } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { aCurrentUser, aWork, anAuthContext } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { SearchOverlay } from './SearchOverlay'

vi.mock('@/api/endpoints', () => ({ catalogApi: { list: vi.fn(), recent: vi.fn(), page: vi.fn() } }))
vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))

/** Answers a search as the server does: the titles that hold the term, those that begin with it first. */
function libraryHolds(...works: Work[]) {
  vi.mocked(catalogApi.recent).mockResolvedValue({ featured: works[0] ?? null, items: works })
  vi.mocked(catalogApi.page).mockImplementation((query, offset, limit) => {
    const term = (query.q ?? '').toLowerCase()
    const starts = (work: Work) => work.title.toLowerCase().startsWith(term)
    const found = works.filter((work) => work.title.toLowerCase().includes(term))
    const items = [...found.filter(starts), ...found.filter((work) => !starts(work))]
    return Promise.resolve({ items: items.slice(offset, offset + limit), total: items.length, offset, limit })
  })
}

beforeEach(() => {
  libraryHolds()
})

function signedIn({ isAdministrator = false, canRequest = true } = {}) {
  vi.mocked(useAuth).mockReturnValue(
    anAuthContext(
      aCurrentUser({
        isAdministrator,
        role: isAdministrator ? 'Administrator' : 'Member',
        permissions: { canRequest, requestsAutoApproved: false, openRequestLimit: null },
      }),
    ),
  )
}

function Location() {
  return <p data-testid="location">{useLocation().pathname + useLocation().search}</p>
}

function renderOverlay(onClose = vi.fn()) {
  renderWithProviders(
    <>
      <SearchOverlay open onClose={onClose} />
      <Location />
    </>,
  )
  return { onClose }
}

describe('SearchOverlay', () => {
  it('SearchOverlay_finds_library_titles_first_and_opens_one_with_Enter', async () => {
    // Arrange
    signedIn()
    libraryHolds(
      aWork({ id: 'w1', title: 'Arrival' }),
      aWork({ id: 'w3', title: 'The Dark Knight' }),
      aWork({ id: 'w2', kind: 'Series', title: 'Dark' }),
    )
    const user = userEvent.setup()
    const { onClose } = renderOverlay()

    // Act — "dark" starts one title and appears inside another; the one it starts wins.
    await user.type(await screen.findByRole('combobox', { name: 'Search titles and pages' }), 'dark')
    await screen.findByRole('option', { name: /The Dark Knight/ })
    await waitFor(() => expect(screen.queryByRole('option', { name: /Arrival/ })).not.toBeInTheDocument())
    const options = screen.getAllByRole('option')
    await user.keyboard('{Enter}')

    // Assert
    expect(options[0]).toHaveTextContent('Dark')
    expect(options[1]).toHaveTextContent('The Dark Knight')
    expect(screen.queryByRole('option', { name: /Arrival/ })).not.toBeInTheDocument()
    expect(onClose).toHaveBeenCalled()
    expect(screen.getByTestId('location')).toHaveTextContent('/series/w2')
  })

  it('SearchOverlay_says_a_film_is_missing_its_file_rather_than_not_downloaded', async () => {
    signedIn()
    libraryHolds(aWork({ id: 'w1', title: 'Arrival', missingFileCount: 1 }))
    const user = userEvent.setup()
    renderOverlay()

    await user.type(await screen.findByRole('combobox'), 'arr')

    expect(await screen.findByRole('option', { name: /Arrival/ })).toHaveTextContent('File missing')
  })

  it('SearchOverlay_asks_the_server_once_typing_pauses_and_never_for_the_whole_library', async () => {
    signedIn()
    libraryHolds(aWork({ id: 'w1', title: 'Arrival' }))
    const user = userEvent.setup()
    renderOverlay()

    // Before anything is typed: the newest titles.
    expect(await screen.findByRole('option', { name: /Arrival/ })).toBeInTheDocument()
    await user.type(screen.getByRole('combobox'), 'arr')
    await waitFor(() => expect(catalogApi.page).toHaveBeenCalled())

    expect(vi.mocked(catalogApi.page).mock.calls.map(([query, offset, limit]) => ({ query, offset, limit }))).toEqual([
      { query: { q: 'arr', sort: 'Relevance' }, offset: 0, limit: 8 },
    ])
    expect(catalogApi.list).not.toHaveBeenCalled()
  })

  it('SearchOverlay_opens_the_best_match_when_Enter_is_pressed_before_the_answer_is_in', async () => {
    // Arrange — the only result on screen while the search runs is the request action.
    signedIn()
    libraryHolds(aWork({ id: 'w2', kind: 'Series', title: 'Dark' }))
    const user = userEvent.setup()
    const { onClose } = renderOverlay()

    // Act
    await user.type(await screen.findByRole('combobox'), 'dark{Enter}')

    // Assert — the title, not the request page that happened to be first.
    await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1))
    expect(screen.getByTestId('location')).toHaveTextContent('/series/w2')
  })

  it('SearchOverlay_forgets_an_Enter_when_the_term_changes_before_the_answer', async () => {
    signedIn()
    let answer: (page: Awaited<ReturnType<typeof catalogApi.page>>) => void = () => {}
    vi.mocked(catalogApi.page).mockImplementationOnce(() => new Promise((resolve) => (answer = resolve)))
    const user = userEvent.setup()
    const { onClose } = renderOverlay()

    await user.type(await screen.findByRole('combobox'), 'dark{Enter}er')
    answer({ items: [aWork({ id: 'w2', title: 'Dark' })], total: 1, offset: 0, limit: 8 })
    await screen.findByRole('option', { name: /movie called “darker”/ })

    expect(onClose).not.toHaveBeenCalled()
  })

  it('SearchOverlay_says_so_when_the_library_cannot_be_searched_and_still_offers_the_pages', async () => {
    signedIn()
    vi.mocked(catalogApi.page).mockRejectedValue(new Error('offline'))
    const user = userEvent.setup()
    renderOverlay()

    await user.type(await screen.findByRole('combobox'), 'home')

    expect(await screen.findByText(/could not be searched right now/)).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Home' })).toBeInTheDocument()
  })

  it('SearchOverlay_hands_the_term_to_the_add_page_instead_of_calling_providers_per_keystroke', async () => {
    // Arrange
    signedIn()
    const user = userEvent.setup()
    renderOverlay()

    // Act
    await user.type(await screen.findByRole('combobox'), 'Past Lives')
    await user.click(screen.getByRole('option', { name: /Request a movie called “Past Lives”/ }))

    // Assert — a member requests; the term travels in the URL, encoded.
    expect(screen.getByTestId('location')).toHaveTextContent('/add?q=Past%20Lives')
  })

  it('SearchOverlay_offers_no_provider_action_to_an_account_that_cannot_request', async () => {
    signedIn({ canRequest: false })
    const user = userEvent.setup()
    renderOverlay()

    await user.type(await screen.findByRole('combobox'), 'Past Lives')

    expect(screen.queryByRole('option', { name: /movie called/ })).not.toBeInTheDocument()
  })

  it('SearchOverlay_lists_administration_pages_only_for_an_administrator', async () => {
    const user = userEvent.setup()

    signedIn()
    const { unmount } = renderWithProviders(<SearchOverlay open onClose={vi.fn()} />)
    await user.type(await screen.findByRole('combobox'), 'index')
    expect(screen.queryByRole('option', { name: /Indexers/ })).not.toBeInTheDocument()
    unmount()

    signedIn({ isAdministrator: true })
    renderWithProviders(<SearchOverlay open onClose={vi.fn()} />)
    await user.type(await screen.findByRole('combobox'), 'index')
    expect(await screen.findByRole('option', { name: /Administration › Indexers/ })).toBeInTheDocument()
  })
})
