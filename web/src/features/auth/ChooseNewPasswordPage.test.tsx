import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { identityApi } from '@/api/endpoints'
import { useAuth } from '@/auth/useAuth'
import { ApiError } from '@/lib/api'
import { aCurrentUser, anAuthContext } from '@/test/factories'
import { renderWithProviders } from '@/test/render'
import { ChooseNewPasswordPage } from './ChooseNewPasswordPage'

vi.mock('@/api/endpoints', () => ({ identityApi: { changePassword: vi.fn() } }))
vi.mock('@/auth/useAuth', () => ({ useAuth: vi.fn() }))

const refreshUser = vi.fn()

beforeEach(() => {
  vi.resetAllMocks()
  vi.mocked(useAuth).mockReturnValue(
    anAuthContext(
      aCurrentUser({
        username: 'nadia',
        mustChangePassword: true,
        recoveryNotice: { kind: 'PasswordReset', at: '2026-12-01T10:00:00Z' },
      }),
      { refreshUser },
    ),
  )
})

describe('ChooseNewPasswordPage', () => {
  it('ChooseNewPasswordPage_says_what_the_administrator_did', () => {
    renderWithProviders(<ChooseNewPasswordPage />)
    expect(screen.getByText(/set a temporary password on your account/)).toBeInTheDocument()
  })

  it('ChooseNewPasswordPage_refuses_a_mismatched_confirmation_without_asking_the_server', async () => {
    const user = userEvent.setup()
    renderWithProviders(<ChooseNewPasswordPage />)
    await user.type(screen.getByLabelText('Password you signed in with'), 'temporary-1')
    await user.type(screen.getByLabelText('New password'), 'a-new-password')
    await user.type(screen.getByLabelText('Confirm new password'), 'another-one')
    await user.click(screen.getByRole('button', { name: 'Save and continue' }))

    expect(await screen.findByText(/do not match/)).toBeInTheDocument()
    expect(identityApi.changePassword).not.toHaveBeenCalled()
  })

  it('ChooseNewPasswordPage_reloads_the_account_after_the_change_so_the_app_opens', async () => {
    const user = userEvent.setup()
    vi.mocked(identityApi.changePassword).mockResolvedValue(undefined)
    renderWithProviders(<ChooseNewPasswordPage />)
    await user.type(screen.getByLabelText('Password you signed in with'), 'temporary-1')
    await user.type(screen.getByLabelText('New password'), 'a-new-password')
    await user.type(screen.getByLabelText('Confirm new password'), 'a-new-password')
    await user.click(screen.getByRole('button', { name: 'Save and continue' }))

    await waitFor(() => expect(refreshUser).toHaveBeenCalled())
    expect(identityApi.changePassword).toHaveBeenCalledWith('temporary-1', 'a-new-password')
  })

  it('ChooseNewPasswordPage_names_the_field_when_the_current_password_is_wrong', async () => {
    const user = userEvent.setup()
    vi.mocked(identityApi.changePassword).mockRejectedValue(new ApiError(401, 'x', 'Invalid username or password'))
    renderWithProviders(<ChooseNewPasswordPage />)
    await user.type(screen.getByLabelText('Password you signed in with'), 'nope-nope')
    await user.type(screen.getByLabelText('New password'), 'a-new-password')
    await user.type(screen.getByLabelText('Confirm new password'), 'a-new-password')
    await user.click(screen.getByRole('button', { name: 'Save and continue' }))

    expect(await screen.findByText('The password you signed in with is not correct.')).toBeInTheDocument()
  })
})
