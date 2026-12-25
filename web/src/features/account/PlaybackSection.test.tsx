import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { playbackApi } from '@/api/endpoints'
import type { PlaybackSettings } from '@/api/types'
import { ApiError } from '@/lib/api'
import { renderWithProviders } from '@/test/render'
import { PlaybackSection } from './PlaybackSection'

vi.mock('@/api/endpoints', () => ({ playbackApi: { settings: vi.fn(), saveSettings: vi.fn() } }))

const defaults: PlaybackSettings = {
  audioLanguage: null,
  subtitleMode: 'Forced',
  subtitleLanguage: null,
  autoplayNext: true,
  saved: false,
}

beforeEach(() => {
  vi.mocked(playbackApi.settings).mockResolvedValue(defaults)
})

describe('PlaybackSection', () => {
  it('says the file defaults apply until the first save, and saves what was chosen', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.saveSettings).mockResolvedValue({
      ...defaults,
      audioLanguage: 'es',
      subtitleMode: 'Always',
      subtitleLanguage: 'en',
      saved: true,
    })
    renderWithProviders(<PlaybackSection />)

    expect(await screen.findByText(/Until you save these, each file plays with its own defaults/)).toBeInTheDocument()
    await user.selectOptions(screen.getByLabelText('Audio language'), 'es')
    await user.selectOptions(screen.getByLabelText('Subtitles'), 'Always')
    await user.selectOptions(await screen.findByLabelText('Subtitle language'), 'en')
    await user.click(screen.getByRole('checkbox', { name: 'Play the next episode automatically' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() =>
      expect(playbackApi.saveSettings).toHaveBeenCalledWith({
        audioLanguage: 'es',
        subtitleMode: 'Always',
        subtitleLanguage: 'en',
        autoplayNext: false,
      }),
    )
    expect(await screen.findByText('Saved.')).toBeInTheDocument()
  })

  it('has no subtitle language to pick while subtitles are off', async () => {
    const user = userEvent.setup()
    renderWithProviders(<PlaybackSection />)

    await user.selectOptions(await screen.findByLabelText('Subtitles'), 'Off')

    expect(screen.queryByLabelText('Subtitle language')).not.toBeInTheDocument()
  })

  it('keeps a saved language the list does not name', async () => {
    vi.mocked(playbackApi.settings).mockResolvedValue({ ...defaults, saved: true, audioLanguage: 'eu' })

    renderWithProviders(<PlaybackSection />)

    expect(await screen.findByLabelText('Audio language')).toHaveValue('eu')
  })

  it('shows the reason when the server refuses the settings', async () => {
    const user = userEvent.setup()
    vi.mocked(playbackApi.saveSettings).mockRejectedValue(
      new ApiError(422, 'playback.invalid_setting', 'That is not a language code.'),
    )
    renderWithProviders(<PlaybackSection />)

    await user.click(await screen.findByRole('button', { name: 'Save' }))

    expect(await screen.findByText('That is not a language code.')).toBeInTheDocument()
  })

  it('says why it could not load, with a retry', async () => {
    vi.mocked(playbackApi.settings).mockRejectedValue(new ApiError(503, 'x', 'Playback is restarting.'))

    renderWithProviders(<PlaybackSection />)

    expect(await screen.findByText('Playback is restarting.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })
})
