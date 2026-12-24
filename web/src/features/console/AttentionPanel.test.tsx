import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { operationsApi } from '@/api/endpoints'
import { api } from '@/lib/api'
import type { AttentionItem, AttentionReport } from '@/api/types'
import { renderWithProviders } from '@/test/render'
import { AttentionPanel } from './AttentionPanel'

vi.mock('@/api/endpoints', () => ({ operationsApi: { attention: vi.fn() } }))
vi.mock('@/lib/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/api')>()),
  api: { post: vi.fn() },
}))

function anItem(overrides: Partial<AttentionItem> = {}): AttentionItem {
  return {
    key: 'goal:1:1',
    kind: 'goal_exhausted',
    severity: 'Error',
    title: 'Gave up on Arrival',
    cause: 'The release was bad.',
    code: null,
    since: new Date(Date.now() - 2 * 3600_000).toISOString(),
    next: 'Nothing, until somebody retries it.',
    nextAt: null,
    action: { kind: 'link', label: 'Open Activity', target: '/activity' },
    ...overrides,
  }
}

function report(items: AttentionItem[]): AttentionReport {
  return { generatedAt: '2026-07-30T10:00:00Z', count: items.length, counts: {}, items }
}

const renderPanel = () => renderWithProviders(<AttentionPanel />)

beforeEach(() => {
  vi.mocked(operationsApi.attention).mockResolvedValue(report([]))
})

describe('AttentionPanel', () => {
  it('AttentionPanel_says_all_is_well_when_nothing_needs_a_person', async () => {
    renderPanel()

    expect(await screen.findByText('Nothing needs you')).toBeInTheDocument()
    expect(screen.getByText('All clear')).toBeInTheDocument()
  })

  it('AttentionPanel_sends_a_library_that_cannot_be_used_to_the_library_folders', async () => {
    vi.mocked(operationsApi.attention).mockResolvedValue(
      report([
        anItem({
          key: 'library:1',
          kind: 'library_conflict',
          title: 'The configured library cannot be used',
          code: 'import.library_conflict',
          action: { kind: 'link', label: 'Open Library folders', target: '/console/library' },
        }),
      ]),
    )

    renderPanel()

    expect(await screen.findByText('The configured library cannot be used')).toBeInTheDocument()
    expect(screen.getByText('Library')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Open Library folders/ })).toHaveAttribute('href', '/console/library')
  })

  it('AttentionPanel_gives_each_item_its_cause_its_next_step_and_where_to_deal_with_it', async () => {
    vi.mocked(operationsApi.attention).mockResolvedValue(
      report([
        anItem(),
        anItem({
          key: 'import:1:1',
          kind: 'import_needs_person',
          severity: 'Warning',
          title: 'The import of Dune is waiting',
          cause: 'The library folder is not there.',
          code: 'import.library_unavailable',
          next: 'It tries again by itself at noon.',
          nextAt: new Date(Date.now() + 10 * 60_000).toISOString(),
          action: { kind: 'link', label: 'See in Imports', target: '/console/imports' },
        }),
      ]),
    )

    renderPanel()

    expect(await screen.findByText('Gave up on Arrival')).toBeInTheDocument()
    expect(screen.getByText('Nothing, until somebody retries it.')).toBeInTheDocument()
    expect(screen.getByText(/The library folder is not there\./)).toBeInTheDocument()
    expect(screen.getByText(/in 10 min/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Open Activity/ })).toHaveAttribute('href', '/activity')
    expect(screen.getByRole('link', { name: /See in Imports/ })).toHaveAttribute('href', '/console/imports')
    expect(screen.getByText('2')).toBeInTheDocument()
  })

  it('AttentionPanel_runs_a_post_action_once_and_re_reads_the_list', async () => {
    const user = userEvent.setup()
    vi.mocked(operationsApi.attention).mockResolvedValue(
      report([
        anItem({
          key: 'command:9:1',
          kind: 'command_failed',
          title: 'A background task failed: AddDownload',
          action: { kind: 'post', label: 'Retry it', target: '/api/operations/commands/9/retry' },
        }),
      ]),
    )
    vi.mocked(api.post).mockResolvedValue(undefined)

    renderPanel()
    await user.click(await screen.findByRole('button', { name: /Retry it/ }))

    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/api/operations/commands/9/retry'))
    expect(await screen.findByRole('button', { name: /Queued/ })).toBeDisabled()
    await waitFor(() => expect(operationsApi.attention).toHaveBeenCalledTimes(2))
  })

  it('AttentionPanel_shows_no_button_for_an_action_that_is_not_a_call_into_this_api', async () => {
    vi.mocked(operationsApi.attention).mockResolvedValue(
      report([anItem({ action: { kind: 'post', label: 'Do it', target: 'https://elsewhere.example/x' } })]),
    )

    renderPanel()

    expect(await screen.findByText('Gave up on Arrival')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Do it/ })).not.toBeInTheDocument()
  })

  it('AttentionPanel_offers_a_retry_when_the_list_cannot_be_read', async () => {
    vi.mocked(operationsApi.attention).mockRejectedValue(new Error('The list failed.'))

    renderPanel()

    expect(await screen.findByText('What needs attention could not be read')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /retry|try again/i })).toBeInTheDocument()
  })
})
