import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { identityApi } from '@/api/endpoints'
import type { AccountSession } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { SessionsSection } from './SessionsSection'

vi.mock('@/api/endpoints', () => ({
  identityApi: { sessions: vi.fn(), endSession: vi.fn(), endOtherSessions: vi.fn() },
}))

function aSession(overrides: Partial<AccountSession> = {}): AccountSession {
  return {
    id: 's-1',
    label: 'Firefox on Linux',
    createdAt: '2026-12-01T10:00:00Z',
    lastActiveAt: '2026-12-01T10:05:00Z',
    expiresAt: '2027-01-01T00:00:00Z',
    isCurrent: false,
    ...overrides,
  }
}

beforeEach(() => vi.resetAllMocks())

describe('SessionsSection', () => {
  it('SessionsSection_marks_this_device_and_offers_to_end_only_the_others', async () => {
    vi.mocked(identityApi.sessions).mockResolvedValue([
      aSession({ id: 'here', label: 'Chrome on Windows', isCurrent: true }),
      aSession(),
    ])
    renderWithProviders(<SessionsSection />)

    expect(await screen.findByText('This device')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Sign out Chrome on Windows' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Sign out Firefox on Linux' })).toBeInTheDocument()
  })

  it('SessionsSection_signs_out_one_session_and_reloads_the_list', async () => {
    const user = userEvent.setup()
    vi.mocked(identityApi.sessions).mockResolvedValue([aSession()])
    vi.mocked(identityApi.endSession).mockResolvedValue(undefined)
    renderWithProviders(<SessionsSection />)

    await user.click(await screen.findByRole('button', { name: 'Sign out Firefox on Linux' }))

    await waitFor(() => expect(identityApi.endSession).toHaveBeenCalledWith('s-1'))
    await waitFor(() => expect(identityApi.sessions).toHaveBeenCalledTimes(2))
  })

  it('SessionsSection_reports_how_many_other_sessions_ended', async () => {
    const user = userEvent.setup()
    vi.mocked(identityApi.sessions).mockResolvedValue([aSession(), aSession({ id: 's-2' })])
    vi.mocked(identityApi.endOtherSessions).mockResolvedValue({ ended: 2 })
    renderWithProviders(<SessionsSection />)

    await user.click(await screen.findByRole('button', { name: 'Sign out all other sessions' }))

    expect(await screen.findByText('Signed out of 2 other sessions.')).toBeInTheDocument()
  })

  it('SessionsSection_shows_a_failure_to_load_instead_of_an_empty_list', async () => {
    vi.mocked(identityApi.sessions).mockRejectedValue(new Error('down'))
    renderWithProviders(<SessionsSection />)
    expect(await screen.findByRole('button', { name: /retry|try again/i })).toBeInTheDocument()
  })
})
