import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { playbackApi } from '@/api/endpoints'
import type { DolbyVisionReport, HardwareReport } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { HardwarePanel } from './HardwarePanel'

vi.mock('@/api/endpoints', () => ({
  playbackApi: {
    hardware: vi.fn(),
    probeHardware: vi.fn(),
  },
}))

const NO_DOLBY_VISION: DolbyVisionReport = {
  supported: false,
  device: null,
  softwareDevice: false,
  withVaapi: false,
  libplacebo: '6.338.2',
  unavailable: 'libplacebo v6.338.2 is older than v7.360: its Dolby Vision picture was seen to come out with blocks and stripes, so it is not used. A newer FFmpeg build is needed.',
  devices: [{ index: 0, name: 'llvmpipe (LLVM 20.1.2, 256 bits)', kind: 'software' }],
  tests: [],
}

function aReport(overrides: Partial<HardwareReport> = {}): HardwareReport {
  return {
    platform: 'Linux x64',
    ffmpegVersion: 'ffmpeg 7.1',
    probedAt: '2026-09-20T10:00:00Z',
    hwaccels: ['vaapi'],
    backends: [{ backend: 'Vaapi', encodes: ['H264', 'Hevc'], decodes: ['h264', 'hevc'] }],
    softwareHevc: true,
    toneMapping: true,
    subtitleOverlay: true,
    dolbyVision: NO_DOLBY_VISION,
    tests: [
      { backend: 'Vaapi', kind: 'Encode', codec: 'H264', passed: true, failure: null },
      { backend: 'Nvenc', kind: 'Encode', codec: 'H264', passed: false, failure: 'Cannot load libcuda.so.1' },
    ],
    ...overrides,
  }
}

const NOTHING_PASSED = aReport({ backends: [], tests: [], hwaccels: [] })

beforeEach(() => {
  vi.mocked(playbackApi.hardware).mockReset()
  vi.mocked(playbackApi.probeHardware).mockReset()
})

describe('HardwarePanel', () => {
  it('HardwarePanel_lists_each_backend_that_passed_with_what_it_encodes_and_decodes', async () => {
    // Arrange
    vi.mocked(playbackApi.hardware).mockResolvedValue(aReport())

    // Act
    renderWithProviders(<HardwarePanel />)

    // Assert
    expect(await screen.findByText('VAAPI')).toBeInTheDocument()
    expect(screen.getByText('encodes H.264, HEVC · decodes H.264, HEVC')).toBeInTheDocument()
    expect(screen.getByText('HDR tone mapping: available')).toBeInTheDocument()
    expect(screen.queryByText(/No hardware backend passed its test/)).not.toBeInTheDocument()
  })

  it('HardwarePanel_says_why_dolby_vision_colour_is_not_read_and_what_that_costs', async () => {
    // Arrange
    vi.mocked(playbackApi.hardware).mockResolvedValue(aReport())

    // Act
    renderWithProviders(<HardwarePanel />)

    // Assert
    expect(await screen.findByText('Dolby Vision colour: unavailable')).toBeInTheDocument()
    expect(screen.getByText(/libplacebo v6\.338\.2 is older than v7\.360/)).toBeInTheDocument()
    expect(screen.getByText(/A profile 5 file is converted with wrong colours/)).toBeInTheDocument()
  })

  it('HardwarePanel_names_the_vulkan_device_that_reads_dolby_vision_colour_and_warns_when_it_is_the_cpu', async () => {
    // Arrange
    vi.mocked(playbackApi.hardware).mockResolvedValue(
      aReport({
        dolbyVision: {
          ...NO_DOLBY_VISION,
          supported: true,
          device: 'llvmpipe (LLVM 22.1.8, 256 bits)',
          softwareDevice: true,
          libplacebo: '7.387.0',
          unavailable: null,
        },
      }),
    )

    // Act
    renderWithProviders(<HardwarePanel />)

    // Assert
    expect(await screen.findByText('Dolby Vision colour: available')).toBeInTheDocument()
    expect(screen.getByText(/read on llvmpipe \(LLVM 22\.1\.8, 256 bits\), a CPU device/)).toBeInTheDocument()
    expect(screen.queryByText(/wrong colours/)).not.toBeInTheDocument()
  })

  it('HardwarePanel_says_every_conversion_runs_on_the_cpu_when_no_backend_passed', async () => {
    // Arrange
    vi.mocked(playbackApi.hardware).mockResolvedValue(NOTHING_PASSED)

    // Act
    renderWithProviders(<HardwarePanel />)

    // Assert
    expect(await screen.findByText(/No hardware backend passed its test/)).toBeInTheDocument()
  })

  it('HardwarePanel_replaces_the_report_with_what_a_new_hardware_test_found', async () => {
    // Arrange — nothing passed at startup; the operator fixed the container and tests again.
    const user = userEvent.setup()
    vi.mocked(playbackApi.hardware).mockResolvedValue(NOTHING_PASSED)
    vi.mocked(playbackApi.probeHardware).mockResolvedValue(
      aReport({ backends: [{ backend: 'Nvenc', encodes: ['H264'], decodes: [] }] }),
    )
    renderWithProviders(<HardwarePanel />)
    expect(await screen.findByText(/No hardware backend passed its test/)).toBeInTheDocument()

    // Act
    await user.click(screen.getByRole('button', { name: 'Run hardware test' }))

    // Assert
    expect(await screen.findByText('NVENC')).toBeInTheDocument()
    expect(screen.getByText('encodes H.264 · decodes in software')).toBeInTheDocument()
    expect(screen.queryByText(/No hardware backend passed its test/)).not.toBeInTheDocument()
    expect(playbackApi.probeHardware).toHaveBeenCalledTimes(1)
  })

  it('HardwarePanel_explains_a_hardware_test_that_could_not_run_and_keeps_the_last_report', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(playbackApi.hardware).mockResolvedValue(aReport())
    vi.mocked(playbackApi.probeHardware).mockRejectedValue(
      new ApiError(409, 'playback.probe_running', 'A hardware test is already running.'),
    )
    renderWithProviders(<HardwarePanel />)
    expect(await screen.findByText('VAAPI')).toBeInTheDocument()

    // Act
    await user.click(screen.getByRole('button', { name: 'Run hardware test' }))

    // Assert
    expect(await screen.findByText('A hardware test is already running.')).toBeInTheDocument()
    expect(screen.getByText('VAAPI')).toBeInTheDocument()
  })

  it('HardwarePanel_offers_a_retry_when_the_report_fails_to_load', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(playbackApi.hardware)
      .mockRejectedValueOnce(new ApiError(500, 'internal', 'Could not load the hardware report.'))
      .mockResolvedValueOnce(aReport())
    renderWithProviders(<HardwarePanel />)

    // Act
    expect(await screen.findByText('Could not load the hardware report.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Retry' }))

    // Assert
    expect(await screen.findByText('VAAPI')).toBeInTheDocument()
  })

  it('HardwarePanel_toggles_the_test_details_with_an_expanded_state', async () => {
    // Arrange
    const user = userEvent.setup()
    vi.mocked(playbackApi.hardware).mockResolvedValue(aReport())
    renderWithProviders(<HardwarePanel />)
    const toggle = await screen.findByRole('button', { name: 'Show test details (2)' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Cannot load libcuda.so.1')).not.toBeInTheDocument()

    // Act
    await user.click(toggle)

    // Assert — the same control now reports itself expanded and points at the list it opened.
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'true'))
    expect(toggle).toHaveAccessibleName('Hide test details')
    const controlled = document.getElementById(toggle.getAttribute('aria-controls') ?? '')
    expect(controlled).toContainElement(screen.getByText('Cannot load libcuda.so.1'))
    expect(screen.getByText('Failed')).toBeInTheDocument()
  })
})
