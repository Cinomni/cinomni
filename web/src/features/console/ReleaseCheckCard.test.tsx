import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { administrationApi } from '@/api/endpoints'
import type { ReleaseCheckStatus } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { ReleaseCheckCard } from './ReleaseCheckCard'

vi.mock('@/api/endpoints', () => ({
  administrationApi: { releases: vi.fn(), checkForReleases: vi.fn() },
}))

function aStatus(overrides: Partial<ReleaseCheckStatus> = {}): ReleaseCheckStatus {
  return {
    channel: 'Alpha',
    state: 'UpToDate',
    installed: '0.1.0-alpha.5',
    newest: {
      version: '0.1.0-alpha.5',
      publishedAt: '2026-12-01T10:00:00Z',
      notesUrl: 'https://github.com/Cinomni/cinomni/releases/tag/0.1.0-alpha.5',
    },
    lastAttemptAt: new Date().toISOString(),
    lastSuccessAt: new Date().toISOString(),
    failure: null,
    nextCheckAt: null,
    ...overrides,
  }
}

function anUpdate(overrides: Partial<ReleaseCheckStatus> = {}): ReleaseCheckStatus {
  return aStatus({
    state: 'UpdateAvailable',
    newest: {
      version: '0.1.0-alpha.10',
      publishedAt: '2026-12-01T10:00:00Z',
      notesUrl: 'https://github.com/Cinomni/cinomni/releases/tag/0.1.0-alpha.10',
    },
    ...overrides,
  })
}

const show = (status: ReleaseCheckStatus) => {
  vi.mocked(administrationApi.releases).mockResolvedValue(status)
  return renderWithProviders(<ReleaseCheckCard />)
}

beforeEach(() => {
  vi.mocked(administrationApi.checkForReleases).mockResolvedValue(aStatus())
})

describe('ReleaseCheckCard', () => {
  it('ReleaseCheckCard_says_nobody_is_asked_while_it_is_off_and_offers_no_check', async () => {
    show(aStatus({ channel: 'Off', state: 'Off', newest: null, lastAttemptAt: null, lastSuccessAt: null }))

    expect(await screen.findByText(/asks nobody\s+whether there is a newer one/)).toBeInTheDocument()
    expect(screen.getByText('0.1.0-alpha.5')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Choose a channel in Settings' })).toHaveAttribute(
      'href',
      '/console/settings#settings-updates',
    )
    expect(screen.queryByRole('button', { name: 'Check now' })).not.toBeInTheDocument()
    expect(administrationApi.checkForReleases).not.toHaveBeenCalled()
  })

  it('ReleaseCheckCard_shows_both_versions_the_notes_and_a_backup_before_the_upgrade_steps', async () => {
    show(anUpdate())

    expect(await screen.findByText('New release')).toBeInTheDocument()
    expect(screen.getByText('0.1.0-alpha.5')).toBeInTheDocument()
    expect(screen.getByText('0.1.0-alpha.10')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Release notes of 0.1.0-alpha.10' })).toHaveAttribute(
      'href',
      'https://github.com/Cinomni/cinomni/releases/tag/0.1.0-alpha.10',
    )

    const steps = screen.getAllByRole('listitem').map((item) => item.textContent)
    const backup = steps.findIndex((step) => step?.includes('Take a backup first'))
    const pull = steps.findIndex((step) => step?.includes('docker compose pull'))
    expect(backup).toBeGreaterThanOrEqual(0)
    expect(backup).toBeLessThan(pull)
    expect(screen.getByText('CINOMNI_IMAGE_TAG=0.1.0-alpha.10')).toBeInTheDocument()
    expect(screen.getByText(/never downloads or installs a version by itself/)).toBeInTheDocument()
  })

  it.each([
    'https://elsewhere.example.test/releases/tag/0.1.0-alpha.10',
    'https://github.com/Cinomni/cinomni.evil/releases/tag/0.1.0-alpha.10',
    'javascript:alert(1)',
  ])('ReleaseCheckCard_links_to_no_page_but_a_release_of_this_project (%s)', async (notesUrl) => {
    show(anUpdate({ newest: { version: '0.1.0-alpha.10', publishedAt: '2026-12-01T10:00:00Z', notesUrl } }))

    await screen.findByText('New release')
    expect(screen.queryByRole('link', { name: /Release notes/ })).not.toBeInTheDocument()
  })

  it.each([
    ['UpToDate', 'Up to date', /runs the newest release of its channel/],
    ['InstalledIsNewer', 'Ahead of this channel', /newer than anything in this channel/],
    ['InstalledIsUnknown', 'Cannot compare', /does not say which version it is/],
    ['AnswerIsOld', 'Not checked lately', /too long ago to say/],
  ] as const)('ReleaseCheckCard_explains_%s_and_shows_no_upgrade_steps', async (state, badge, text) => {
    show(aStatus({ state }))

    expect(await screen.findByText(badge)).toBeInTheDocument()
    expect(screen.getByText(text)).toBeInTheDocument()
    expect(screen.queryByText(/CINOMNI_IMAGE_TAG/)).not.toBeInTheDocument()
  })

  it('ReleaseCheckCard_says_when_the_channel_is_empty', async () => {
    show(aStatus({ channel: 'Stable', state: 'NothingInChannel', newest: null }))

    expect(await screen.findByText('No release has been published in this channel yet.')).toBeInTheDocument()
    expect(screen.getByText('None known')).toBeInTheDocument()
    expect(screen.getByText(/Stable: finished releases only/)).toBeInTheDocument()
  })

  it('ReleaseCheckCard_keeps_the_last_answer_beside_a_failure_told_in_words', async () => {
    show(anUpdate({ failure: { reason: 'unreachable', status: null }, lastSuccessAt: '2020-01-01T10:00:00Z' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('GitHub could not be reached.')
    expect(alert).toHaveTextContent('What is shown here is from the last check that worked.')
    expect(alert).not.toHaveTextContent('unreachable')
    expect(screen.getByText('0.1.0-alpha.10')).toBeInTheDocument()
  })

  it.each([
    [{ reason: 'http_status', status: 503 }, 'GitHub answered with an error (HTTP 503).'],
    [{ reason: 'rate_limited', status: 403 }, 'GitHub asked this address to wait before asking again.'],
    [{ reason: 'a_code_from_a_later_version', status: null }, 'The last check did not work.'],
  ])('ReleaseCheckCard_never_shows_a_raw_code (%o)', async (failure, text) => {
    show(aStatus({ state: 'NotChecked', newest: null, lastSuccessAt: null, failure }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(text)
    expect(alert).not.toHaveTextContent(failure.reason)
    expect(alert).not.toHaveTextContent('What is shown here is from the last check that worked.')
  })

  it('ReleaseCheckCard_does_not_call_a_check_that_has_not_finished_a_failed_one', async () => {
    show(aStatus({ failure: { reason: 'unfinished', status: null } }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('The last check has not finished')
    expect(alert).not.toHaveTextContent('did not work')
  })

  it('ReleaseCheckCard_promises_a_first_check_only_before_any_was_tried', async () => {
    show(aStatus({ state: 'NotChecked', newest: null, lastAttemptAt: null, lastSuccessAt: null }))
    expect(await screen.findByText(/within a quarter of an hour/)).toBeInTheDocument()
  })

  it('ReleaseCheckCard_says_it_is_tried_again_after_a_first_failure', async () => {
    show(aStatus({ state: 'NotChecked', newest: null, lastSuccessAt: null, failure: { reason: 'timeout', status: null } }))
    expect(await screen.findByText(/tried again by itself/)).toBeInTheDocument()
    expect(screen.queryByText(/within a quarter of an hour/)).not.toBeInTheDocument()
  })

  it('ReleaseCheckCard_checks_on_request_and_shows_what_that_learned', async () => {
    const user = userEvent.setup()
    show(aStatus())
    await screen.findByText('Up to date')

    vi.mocked(administrationApi.releases).mockResolvedValue(anUpdate())
    await user.click(screen.getByRole('button', { name: 'Check now' }))

    expect(await screen.findByText('New release')).toBeInTheDocument()
    expect(administrationApi.checkForReleases).toHaveBeenCalledOnce()
  })

  it('ReleaseCheckCard_shows_the_wait_the_server_asks_for', async () => {
    const user = userEvent.setup()
    vi.mocked(administrationApi.checkForReleases).mockRejectedValue(
      new ApiError(429, 'updates.too_soon', 'GitHub was asked a short while ago. Try again in 4 minutes.'),
    )
    show(aStatus())

    await user.click(await screen.findByRole('button', { name: 'Check now' }))

    expect(await screen.findByText('GitHub was asked a short while ago. Try again in 4 minutes.')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Check now' })).toBeEnabled())
  })

  it('ReleaseCheckCard_says_when_the_status_cannot_be_read', async () => {
    vi.mocked(administrationApi.releases).mockRejectedValue(new ApiError(500, 'server_error', 'Something failed.'))
    renderWithProviders(<ReleaseCheckCard />)

    expect(await screen.findByText('What is known about releases could not be read')).toBeInTheDocument()
    expect(screen.getByText('Something failed.')).toBeInTheDocument()
  })
})
