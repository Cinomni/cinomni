import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { SetupChecklist } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { SETUP_STEP_TEXT } from './adminText'
import { SetupChecklistCard } from './SetupChecklistCard'

vi.mock('@/api/endpoints', () => ({ administrationApi: { setup: vi.fn(), decideSetup: vi.fn() } }))

function aChecklist(overrides: Partial<SetupChecklist> = {}): SetupChecklist {
  return {
    playbackOnly: false,
    playbackOnlyByConfiguration: false,
    complete: false,
    steps: [
      { id: 'storage', state: 'done', reason: null, link: '/console', group: 'core', skippable: false },
      { id: 'backups', state: 'todo', reason: 'backup.none_yet', link: '/console', group: 'core', skippable: true },
      { id: 'sources', state: 'todo', reason: 'discovery.no_indexer', link: '/console/indexers', group: 'acquisition', skippable: true },
    ],
    ...overrides,
  }
}

beforeEach(() => {
  vi.mocked(administrationApi.setup).mockResolvedValue(aChecklist())
  vi.mocked(administrationApi.decideSetup).mockResolvedValue(aChecklist())
})

describe('SetupChecklistCard', () => {
  it('SetupChecklistCard_lists_each_step_with_its_state_and_the_reason_it_is_not_done', async () => {
    renderWithProviders(<SetupChecklistCard />)

    expect(await screen.findByText('Backups run and have a good copy')).toBeInTheDocument()
    expect(screen.getByText('No backup has been taken yet. Use Back up now.')).toBeInTheDocument()
    expect(screen.getByText('2 steps left')).toBeInTheDocument()
  })

  it('SetupChecklistCard_stops_telling_what_to_do_once_a_step_is_done', async () => {
    const everyStep = Object.keys(SETUP_STEP_TEXT)
    vi.mocked(administrationApi.setup).mockResolvedValue(
      aChecklist({
        steps: everyStep.map((id) => ({ id, state: 'done', reason: null, link: '/console', group: 'core', skippable: true })),
      }),
    )

    renderWithProviders(<SetupChecklistCard />)

    expect(await screen.findAllByText('Done')).toHaveLength(everyStep.length)
    for (const { title, hint } of Object.values(SETUP_STEP_TEXT)) {
      expect(screen.getByText(title)).toBeInTheDocument()
      expect(screen.queryByText(hint)).not.toBeInTheDocument()
    }
  })

  it('SetupChecklistCard_renders_nothing_once_the_server_says_the_list_is_complete', async () => {
    vi.mocked(administrationApi.setup).mockResolvedValue(aChecklist({ complete: true }))

    const { container } = renderWithProviders(<SetupChecklistCard />)

    await vi.waitFor(() => expect(administrationApi.setup).toHaveBeenCalled())
    await vi.waitFor(() => expect(container).toBeEmptyDOMElement())
  })

  it('SetupChecklistCard_sends_the_playback_only_decision_when_asked', async () => {
    const user = userEvent.setup()
    renderWithProviders(<SetupChecklistCard />)

    await user.click(await screen.findByRole('button', { name: 'I only want to play my own media' }))

    expect(administrationApi.decideSetup).toHaveBeenCalledWith('playback_only', true)
  })

  it('SetupChecklistCard_offers_to_undo_playback_only_and_hides_the_skipped_acquisition_steps', async () => {
    vi.mocked(administrationApi.setup).mockResolvedValue(
      aChecklist({
        playbackOnly: true,
        steps: [
          { id: 'backups', state: 'todo', reason: 'backup.none_yet', link: '/console', group: 'core', skippable: true },
          { id: 'sources', state: 'skipped', reason: null, link: '/console/indexers', group: 'acquisition', skippable: true },
        ],
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<SetupChecklistCard />)

    const undo = await screen.findByRole('button', { name: 'Add downloading back to the list' })
    expect(screen.queryByText('An indexer is connected')).not.toBeInTheDocument()
    await user.click(undo)

    expect(administrationApi.decideSetup).toHaveBeenCalledWith('playback_only', false)
  })

  it('SetupChecklistCard_explains_an_installation_without_a_download_engine_and_offers_no_way_to_undo_it', async () => {
    vi.mocked(administrationApi.setup).mockResolvedValue(
      aChecklist({
        playbackOnly: true,
        playbackOnlyByConfiguration: true,
        steps: [
          { id: 'backups', state: 'todo', reason: 'backup.none_yet', link: '/console', group: 'core', skippable: true },
          { id: 'engine', state: 'skipped', reason: 'downloads.not_configured', link: '/console', group: 'acquisition', skippable: true },
        ],
      }),
    )

    renderWithProviders(<SetupChecklistCard />)

    expect(await screen.findByText(/This installation has no download engine/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Add downloading back to the list' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'I only want to play my own media' })).not.toBeInTheDocument()
  })

  it('SetupChecklistCard_states_a_failed_read_and_offers_a_retry', async () => {
    vi.mocked(administrationApi.setup).mockRejectedValue(new ApiError(500, 'x', 'The checklist is unavailable.'))

    renderWithProviders(<SetupChecklistCard />)

    expect(await screen.findByText('The checklist is unavailable.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /retry/i })).toBeInTheDocument()
  })
})
