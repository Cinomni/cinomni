import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { AuditLine } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { AuditLogPage } from './AuditLogPage'

vi.mock('@/api/endpoints', () => ({ administrationApi: { audit: vi.fn() } }))

function aLine(id: string, overrides: Partial<AuditLine> = {}): AuditLine {
  return {
    id,
    at: '2026-07-30T10:00:00Z',
    actorId: null,
    source: 'admin',
    action: 'backup.created',
    subjectType: 'backup',
    subjectId: null,
    subjectLabel: null,
    outcome: 'Succeeded',
    detail: null,
    ...overrides,
  }
}

describe('AuditLogPage', () => {
  it('AuditLogPage_says_nothing_is_recorded_when_the_log_is_empty', async () => {
    vi.mocked(administrationApi.audit).mockResolvedValue({ items: [], nextCursor: null })

    renderWithProviders(<AuditLogPage />)

    expect(await screen.findByText('Nothing recorded yet')).toBeInTheDocument()
  })

  it('AuditLogPage_reads_the_next_page_with_the_cursor_the_server_gave', async () => {
    vi.mocked(administrationApi.audit)
      .mockResolvedValueOnce({ items: [aLine('1')], nextCursor: 'next-1' })
      .mockResolvedValueOnce({ items: [aLine('2', { action: 'setting.changed', source: 'setting', outcome: 'Failed' })], nextCursor: null })
    const user = userEvent.setup()
    renderWithProviders(<AuditLogPage />)

    await user.click(await screen.findByRole('button', { name: 'Show older' }))

    expect(await screen.findByText('Setting changed')).toBeInTheDocument()
    expect(administrationApi.audit).toHaveBeenLastCalledWith('next-1')
    expect(screen.queryByRole('button', { name: 'Show older' })).not.toBeInTheDocument()
  })
})
