import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import { renderWithProviders } from '@/test/render'
import { DiagnosticsCard } from './DiagnosticsCard'

vi.mock('@/api/endpoints', () => ({ administrationApi: { diagnostics: vi.fn() } }))

describe('DiagnosticsCard', () => {
  it('DiagnosticsCard_shows_the_whole_report_and_what_it_holds_before_anything_is_saved', async () => {
    vi.mocked(administrationApi.diagnostics).mockResolvedValue({
      generatedAt: '2026-07-30T10:00:00Z',
      version: '9.9.9',
      uptimeSeconds: 12,
    })
    const user = userEvent.setup()
    renderWithProviders(<DiagnosticsCard />)

    await user.click(screen.getByRole('button', { name: /Export diagnostics/ }))

    expect(await screen.findByText('What is never in it')).toBeInTheDocument()
    const report = await screen.findByLabelText('Diagnostic report')
    expect(report).toHaveTextContent('"version": "9.9.9"')
    expect(screen.getByRole('button', { name: 'Download' })).toBeEnabled()
  })

  it('DiagnosticsCard_keeps_download_disabled_when_the_report_could_not_be_built', async () => {
    vi.mocked(administrationApi.diagnostics).mockRejectedValue(new Error('boom'))
    const user = userEvent.setup()
    renderWithProviders(<DiagnosticsCard />)

    await user.click(screen.getByRole('button', { name: /Export diagnostics/ }))

    expect(await screen.findByText('boom')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Download' })).toBeDisabled()
  })
})
