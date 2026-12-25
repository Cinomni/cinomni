import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { administrationApi, downloadsApi, healthApi, operationsApi, systemApi } from '@/api/endpoints'
import type { SystemInfo, TunnelEgressStatus } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { SystemPage } from './SystemPage'

vi.mock('@/api/endpoints', () => ({
  healthApi: { ready: vi.fn() },
  downloadsApi: { tunnel: vi.fn() },
  systemApi: { info: vi.fn() },
  operationsApi: { queue: vi.fn(), attention: vi.fn() },
  administrationApi: {
    setup: vi.fn(),
    storage: vi.fn(),
    backup: vi.fn(),
    refreshStorage: vi.fn(),
    releases: vi.fn(),
  },
}))

function aBuild(overrides: Partial<SystemInfo> = {}): SystemInfo {
  return {
    version: '1.0.0',
    informationalVersion: '1.0.0',
    commit: null,
    buildDate: null,
    ...overrides,
  }
}

function aTunnel(overrides: Partial<TunnelEgressStatus> = {}): TunnelEgressStatus {
  return {
    configured: true,
    policy: 'Block',
    verified: true,
    reason: 'tunnel-egress-verified',
    tunnelDevice: 'tun0',
    heldTaskCount: 0,
    transitionSequence: 4,
    observedAt: '2026-07-30T10:00:00Z',
    ...overrides,
  }
}

beforeEach(() => {
  vi.mocked(healthApi.ready).mockResolvedValue({ status: 'Healthy', checks: [] })
  vi.mocked(downloadsApi.tunnel).mockResolvedValue(aTunnel())
  vi.mocked(systemApi.info).mockResolvedValue(aBuild())
  vi.mocked(operationsApi.attention).mockResolvedValue({ generatedAt: '2026-07-30T10:00:00Z', count: 0, counts: {}, items: [] })
  vi.mocked(operationsApi.queue).mockResolvedValue({ outboxPending: 0, oldestOutboxAgeSeconds: 0, commandsByState: {} })
  vi.mocked(administrationApi.setup).mockResolvedValue({ playbackOnly: false, playbackOnlyByConfiguration: false, complete: true, steps: [] })
  vi.mocked(administrationApi.storage).mockResolvedValue({
    generatedAt: '2026-07-30T10:00:00Z',
    floorBytes: 1,
    simulationActive: false,
    scan: { running: false, runningSince: null, lastCompletedAt: null, complete: null, hardlinksDetected: null },
    areas: [],
    recycle: { present: false, files: 0, logicalBytes: 0, physicalBytes: 0, oldestAt: null },
    preparedCopies: { copies: 0, bytes: 0 },
    totals: null,
  })
  vi.mocked(administrationApi.backup).mockResolvedValue({
    enabled: true,
    running: false,
    intervalSeconds: 86400,
    keepCount: 7,
    nextDueAt: null,
    newest: {
      state: 'none',
      name: null,
      createdAt: null,
      sizeBytes: null,
      ageSeconds: null,
      checkedAt: null,
      reasonCode: null,
      nextAction: null,
    },
    lastVerified: null,
    restoration: 'unknown',
    lastSuccess: null,
    lastFailure: null,
    recentRuns: [],
    sets: [],
    setsAvailable: true,
    historyAvailable: true,
  })
  vi.mocked(administrationApi.releases).mockResolvedValue({
    channel: 'Off',
    state: 'Off',
    installed: '0.9.0',
    newest: null,
    lastAttemptAt: null,
    lastSuccessAt: null,
    failure: null,
    nextCheckAt: null,
  })
})

describe('SystemPage build panel', () => {
  it('SystemPage_states_a_build_identity_it_could_not_read_instead_of_hiding_it', async () => {
    // Arrange — the layout footer swallows this failure because it is chrome. This page is
    // diagnostic, so here an unreadable build identity is the finding, not a reason to show nothing.
    vi.mocked(systemApi.info).mockRejectedValue(
      new ApiError(503, 'system.unavailable', 'The build identity could not be read.'),
    )

    // Act
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findByText('Build identity could not be read')).toBeInTheDocument()
    expect(screen.getByText('The build identity could not be read.')).toBeInTheDocument()
  })

  it('SystemPage_does_not_repeat_the_same_version_twice_on_an_unstamped_build', async () => {
    // Arrange — a development build reports the same string in both fields; showing it as two rows
    // would read as a rendering mistake rather than as the two distinct facts it is on a real build.
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findAllByText('1.0.0')).toHaveLength(1)
    expect(screen.queryByText('Release number')).not.toBeInTheDocument()
  })

  it('SystemPage_leaves_out_commit_and_build_date_the_build_never_carried', async () => {
    // Arrange — null here is a fact about the build, not missing data. An empty "Commit —" row would
    // dress it up as something that failed to load.
    renderWithProviders(<SystemPage />)

    // Assert
    await screen.findByText('Version')
    expect(screen.queryByText('Commit')).not.toBeInTheDocument()
    expect(screen.queryByText('Built')).not.toBeInTheDocument()
    expect(screen.getByText(/Nothing stamped them/)).toBeInTheDocument()
  })

  it('SystemPage_shows_the_release_number_commit_and_date_a_stamped_build_does_carry', async () => {
    // Arrange — the contrast case: an image build, where all four fields say something different.
    vi.mocked(systemApi.info).mockResolvedValue(
      aBuild({
        version: '1.2.3',
        informationalVersion: '1.2.3-beta.1+a1b2c3d',
        commit: 'a1b2c3d',
        buildDate: '2026-09-02T01:00:00+00:00',
      }),
    )

    // Act
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findByText('1.2.3-beta.1+a1b2c3d')).toBeInTheDocument()
    expect(screen.getByText('1.2.3')).toBeInTheDocument()
    expect(screen.getByText('a1b2c3d')).toBeInTheDocument()
    expect(screen.queryByText(/Nothing stamped them/)).not.toBeInTheDocument()
  })
})

describe('SystemPage', () => {
  it('SystemPage_says_whether_new_releases_are_looked_for', async () => {
    renderWithProviders(<SystemPage />)

    expect(await screen.findByText('Choose a channel in Settings')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'New releases' })).toBeInTheDocument()
  })

  it('SystemPage_names_the_dependency_behind_a_degraded_readiness', async () => {
    // Arrange — readiness answers 200 when degraded, so the status alone would not tell an operator
    // which dependency slipped.
    vi.mocked(healthApi.ready).mockResolvedValue({
      status: 'Degraded',
      checks: [
        { name: 'postgres', status: 'Healthy' },
        { name: 'sidecar', status: 'Degraded' },
      ],
    })

    // Act
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findByText('Torrent sidecar')).toBeInTheDocument()
    expect(screen.getAllByText('Degraded').length).toBeGreaterThan(0)
  })

  it('SystemPage_reads_an_unconfigured_tunnel_as_ordinary_rather_than_as_a_fault', async () => {
    // Arrange — the VPN is opt-in, so no tunnel is a supported installation, not a misconfiguration.
    vi.mocked(downloadsApi.tunnel).mockResolvedValue(aTunnel({ configured: false, verified: false, reason: 'tunnel-guard-disabled' }))

    // Act
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findByText('No tunnel')).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('SystemPage_warns_that_a_configured_tunnel_is_unverified_and_says_why', async () => {
    // Arrange — silence is never health: an unreachable sidecar is unverified, not fine.
    vi.mocked(downloadsApi.tunnel).mockResolvedValue(
      aTunnel({ verified: false, reason: 'sidecar-unreachable', heldTaskCount: 2 }),
    )

    // Act
    renderWithProviders(<SystemPage />)

    // Assert — the machine-readable reason reaches the operator as a sentence, never raw.
    expect(await screen.findByText('Unverified')).toBeInTheDocument()
    expect(screen.getByText(/sidecar cannot be reached/i)).toBeInTheDocument()
    expect(screen.queryByText('sidecar-unreachable')).not.toBeInTheDocument()
    expect(screen.getByRole('alert')).toBeInTheDocument()
  })
})

describe('SystemPage readiness', () => {
  it('SystemPage_says_what_a_degraded_check_means_and_what_to_do_next', async () => {
    // Arrange
    vi.mocked(healthApi.ready).mockResolvedValue({
      status: 'Degraded',
      checks: [
        { name: 'postgres', status: 'Healthy' },
        { name: 'library-storage', status: 'Degraded' },
      ],
    })

    // Act
    renderWithProviders(<SystemPage />)

    // Assert — one line of cause and next action for the degraded check only.
    expect(await screen.findByText(/The library folder is missing, unreadable or low on space/)).toBeInTheDocument()
    expect(screen.queryByText(/The database does not answer/)).not.toBeInTheDocument()
  })
})

describe('SystemPage playback only', () => {
  it('SystemPage_does_not_describe_torrent_traffic_when_no_download_engine_is_installed', async () => {
    // Arrange
    vi.mocked(administrationApi.setup).mockResolvedValue({
      playbackOnly: true,
      playbackOnlyByConfiguration: true,
      complete: false,
      steps: [{ id: 'engine', state: 'skipped', reason: 'downloads.not_configured', link: '/console', group: 'acquisition', skippable: true }],
    })

    // Act
    renderWithProviders(<SystemPage />)

    // Assert
    expect(await screen.findByText('No download engine')).toBeInTheDocument()
    expect(screen.queryByText(/Torrent traffic leaves over the ordinary network connection/)).not.toBeInTheDocument()
  })

  it('SystemPage_does_not_report_a_torrent_sidecar_as_healthy_when_none_is_installed', async () => {
    vi.mocked(healthApi.ready).mockResolvedValue({ status: 'Healthy', checks: [{ name: 'sidecar', status: 'Healthy' }] })
    vi.mocked(administrationApi.setup).mockResolvedValue({
      playbackOnly: true,
      playbackOnlyByConfiguration: true,
      complete: false,
      steps: [{ id: 'engine', state: 'skipped', reason: 'downloads.not_configured', link: '/console', group: 'acquisition', skippable: true }],
    })

    renderWithProviders(<SystemPage />)

    expect(await screen.findByText('Not installed')).toBeInTheDocument()
  })

  it('SystemPage_says_an_engine_nobody_uses_is_not_used_instead_of_healthy_or_failing', async () => {
    vi.mocked(healthApi.ready).mockResolvedValue({ status: 'Healthy', checks: [{ name: 'sidecar', status: 'Healthy' }] })
    vi.mocked(downloadsApi.tunnel).mockResolvedValue(aTunnel({ verified: false, reason: 'sidecar-unreachable' }))
    vi.mocked(administrationApi.setup).mockResolvedValue({
      playbackOnly: true,
      playbackOnlyByConfiguration: false,
      complete: true,
      steps: [{ id: 'engine', state: 'skipped', reason: 'downloads.not_used', link: '/console', group: 'acquisition', skippable: true }],
    })

    renderWithProviders(<SystemPage />)

    expect(await screen.findAllByText('Not used')).toHaveLength(2)
    expect(screen.queryByText('Unverified')).not.toBeInTheDocument()
  })

  it('SystemPage_still_shows_a_failing_engine_when_the_server_does_not_say_it_is_unused', async () => {
    vi.mocked(healthApi.ready).mockResolvedValue({ status: 'Degraded', checks: [{ name: 'sidecar', status: 'Degraded' }] })
    vi.mocked(administrationApi.setup).mockResolvedValue({
      playbackOnly: true,
      playbackOnlyByConfiguration: false,
      complete: true,
      steps: [{ id: 'engine', state: 'skipped', reason: 'downloads.egress_unverified', link: '/console', group: 'acquisition', skippable: true }],
    })

    renderWithProviders(<SystemPage />)

    expect(await screen.findByText(/The download engine does not answer/)).toBeInTheDocument()
    expect(screen.queryByText('Not used')).not.toBeInTheDocument()
  })
})
