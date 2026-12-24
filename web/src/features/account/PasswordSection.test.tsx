import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { identityApi } from '@/api/endpoints'
import { renderWithProviders } from '@/test/render'
import { PasswordSection } from './PasswordSection'

vi.mock('@/api/endpoints', () => ({ identityApi: { changePassword: vi.fn() } }))

describe('PasswordSection', () => {
  it('PasswordSection_refreshes_the_list_of_sessions_once_the_password_is_changed', async () => {
    // Every other session ends with the change; a list that kept showing them would be stale.
    vi.mocked(identityApi.changePassword).mockResolvedValue(undefined)
    const user = userEvent.setup()
    const { queryClient } = renderWithProviders(<PasswordSection />)
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')

    await user.type(screen.getByLabelText('Current password'), 'old-secret-1')
    await user.type(screen.getByLabelText('New password'), 'new-secret-22')
    await user.type(screen.getByLabelText('Confirm new password'), 'new-secret-22')
    await user.click(screen.getByRole('button', { name: 'Change password' }))

    await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: ['account', 'sessions'] }))
  })
})
