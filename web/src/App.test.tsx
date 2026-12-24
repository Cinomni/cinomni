// What a signed-in person meets at an address that leads nowhere. The API is what protects anything; this is
// about not being taken to Home without a word, and about not offering a member what is not theirs.
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClientProvider } from '@tanstack/react-query'
import { render, screen, within } from '@testing-library/react'
import type { ReactNode } from 'react'
import { MemoryRouter } from 'react-router'
import { notificationsApi, operationsApi, requestsApi, systemApi } from '@/api/endpoints'
import { useAuth } from '@/auth/useAuth'
import { aCurrentUser, anAuthContext } from '@/test/factories'
import { testQueryClient } from '@/test/render'
import { App } from './App'

vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))
vi.mock('./realtime/RealtimeProvider', () => ({ RealtimeProvider: ({ children }: { children: ReactNode }) => <>{children}</> }))
vi.mock('./features/home/HomePage', () => ({ HomePage: () => <p>The front page</p> }))
vi.mock('./features/activity/ActivityPage', () => ({ ActivityPage: () => <p>The activity page</p> }))
vi.mock('./features/console/SystemPage', () => ({ SystemPage: () => <p>The system page</p> }))
vi.mock('@/api/endpoints', async (original) => ({
  ...(await original<typeof import('@/api/endpoints')>()),
  requestsApi: { pendingCount: vi.fn() },
  notificationsApi: { unreadCount: vi.fn() },
  operationsApi: { attention: vi.fn() },
  systemApi: { info: vi.fn() },
}))

function openAt(address: string, isAdministrator: boolean) {
  vi.mocked(useAuth).mockReturnValue(
    anAuthContext(aCurrentUser({ isAdministrator, role: isAdministrator ? 'Administrator' : 'Member' })),
  )
  render(
    <QueryClientProvider client={testQueryClient()}>
      <MemoryRouter initialEntries={[address]}>
        <App />
      </MemoryRouter>
    </QueryClientProvider>,
  )
  return within(screen.getByRole('main'))
}

beforeEach(() => {
  vi.mocked(requestsApi.pendingCount).mockResolvedValue({ count: 0 })
  vi.mocked(notificationsApi.unreadCount).mockResolvedValue({ count: 0 })
  vi.mocked(operationsApi.attention).mockResolvedValue({ generatedAt: '2026-01-01T00:00:00Z', count: 0, counts: {}, items: [] })
  vi.mocked(systemApi.info).mockResolvedValue({ version: '1.0.0', informationalVersion: '1.0.0', commit: null, buildDate: null })
})

describe('App at an address that leads nowhere', () => {
  it.each(['/no-such-page', '/movies/extra', '/watch'])('App_says_%s_was_not_found_and_gives_a_member_ways_on', (address) => {
    const main = openAt(address, false)

    expect(main.queryByText('The front page')).not.toBeInTheDocument()
    expect(main.getByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
    expect(main.getByText(address)).toBeInTheDocument()
    expect(main.getByRole('link', { name: 'Go to Home' })).toHaveAttribute('href', '/')
    expect(main.getByRole('link', { name: 'Movies' })).toHaveAttribute('href', '/movies')
    expect(main.queryByRole('link', { name: 'Administration' })).not.toBeInTheDocument()
  })

  it('App_offers_an_administrator_the_console_as_well', () => {
    const main = openAt('/no-such-page', true)

    expect(main.getByRole('link', { name: 'Administration' })).toHaveAttribute('href', '/console')
  })

  it('App_keeps_an_administrator_in_the_console_at_a_console_address_that_does_not_exist', () => {
    const main = openAt('/console/no-such-section', true)

    expect(main.getByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
    expect(main.getByText('/console/no-such-section')).toBeInTheDocument()
    expect(main.getByRole('navigation', { name: 'Console sections' })).toBeInTheDocument()
    expect(main.getByRole('link', { name: 'Go to System' })).toHaveAttribute('href', '/console')
  })

  it.each(['/console/no-such-section', '/console/users', '/activity', '/downloads'])(
    'App_tells_a_member_at_%s_the_same_thing_whether_the_page_exists_or_not',
    (address) => {
      const main = openAt(address, false)

      expect(main.getByText('Administrators only')).toBeInTheDocument()
      expect(main.queryByRole('heading', { name: 'Page not found' })).not.toBeInTheDocument()
      expect(main.queryByRole('navigation', { name: 'Console sections' })).not.toBeInTheDocument()
      expect(main.queryByText('The front page')).not.toBeInTheDocument()
    },
  )

  it('App_still_follows_the_addresses_that_moved', () => {
    expect(openAt('/downloads', true).getByText('The activity page')).toBeInTheDocument()
  })

  it('App_still_opens_the_console_from_the_old_settings_address', () => {
    expect(openAt('/settings', true).getByText('The system page')).toBeInTheDocument()
  })
})
