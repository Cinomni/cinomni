import { useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { playbackApi } from '@/api/endpoints'
import type { PlaybackSettings, SubtitleMode } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { languageName } from '@/features/player/trackLabels'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { Checkbox } from '@/ui/Checkbox'
import { ErrorState } from '@/ui/ErrorState'
import { Select } from '@/ui/Select'
import { Skeleton } from '@/ui/Skeleton'

/** The languages offered by name; a code the account already saved is kept even when it is not here. */
const LANGUAGES: readonly string[] = [
  'en',
  'es',
  'fr',
  'de',
  'it',
  'pt',
  'nl',
  'sv',
  'da',
  'no',
  'fi',
  'pl',
  'cs',
  'ru',
  'tr',
  'ar',
  'he',
  'hi',
  'ja',
  'ko',
  'zh',
]

const SUBTITLE_MODES: readonly { value: SubtitleMode; label: string }[] = [
  { value: 'Off', label: 'Off' },
  { value: 'Forced', label: 'Only where the dialogue is in another language' },
  { value: 'Always', label: 'Always' },
]

type Draft = Omit<PlaybackSettings, 'saved'>

function languageOptions(saved: string | null) {
  const codes = saved && !LANGUAGES.includes(saved) ? [...LANGUAGES, saved] : LANGUAGES
  return codes.map((code) => (
    <option key={code} value={code}>
      {languageName(code)}
    </option>
  ))
}

/**
 * How this account likes to watch: the language of the sound, whether and in which language to show
 * subtitles, and whether the next episode starts by itself. They apply on every device, to every title
 * the viewer has not picked a track for — a track picked in the player is remembered for that series
 * and wins. The quality picked in the player is a different thing: it stays on the device.
 */
export function PlaybackSection() {
  // Held here, not in the form: a save re-keys the form, and the confirmation has to outlive that.
  const [justSaved, setJustSaved] = useState(false)
  const settings = useQuery({
    queryKey: ['playback', 'settings'],
    queryFn: ({ signal }) => playbackApi.settings(signal),
  })

  return (
    <Card as="section" className="space-y-3">
      <h2 className="font-medium text-fg">Playback</h2>
      {settings.isPending ? (
        <div role="status" aria-label="Loading playback settings" className="space-y-2">
          <Skeleton className="h-10" />
          <Skeleton className="h-10" />
        </div>
      ) : settings.isError ? (
        <ErrorState
          title="Your playback settings could not be loaded"
          message={errorMessage(settings.error)}
          onRetry={() => void settings.refetch()}
        />
      ) : (
        <PlaybackForm
          // A fresh form once a save lands, so "unsaved changes" always means changes since the server's copy.
          key={JSON.stringify(settings.data)}
          initial={settings.data}
          justSaved={justSaved}
          onJustSaved={setJustSaved}
        />
      )}
    </Card>
  )
}

function PlaybackForm({
  initial,
  justSaved,
  onJustSaved,
}: {
  initial: PlaybackSettings
  justSaved: boolean
  onJustSaved: (saved: boolean) => void
}) {
  const queryClient = useQueryClient()
  const [draft, setDraft] = useState<Draft>({
    audioLanguage: initial.audioLanguage,
    subtitleMode: initial.subtitleMode,
    subtitleLanguage: initial.subtitleLanguage,
    autoplayNext: initial.autoplayNext,
  })

  const save = useMutation({
    mutationFn: () => playbackApi.saveSettings(draft),
    onSuccess: (saved) => {
      queryClient.setQueryData(['playback', 'settings'], saved)
      onJustSaved(true)
    },
  })

  const change = (patch: Partial<Draft>) => {
    onJustSaved(false)
    setDraft((current) => ({ ...current, ...patch }))
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    save.mutate()
  }

  return (
    <form onSubmit={submit} className="space-y-4">
      <p className="text-sm text-muted">
        {initial.saved
          ? 'These apply on every device, to a title you have not picked a track for.'
          : 'Until you save these, each file plays with its own defaults.'}
      </p>

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <Select
          className="w-full min-w-0"
          label="Audio language"
          value={draft.audioLanguage ?? ''}
          onChange={(event) => change({ audioLanguage: event.target.value || null })}
        >
          <option value="">Whatever the file plays</option>
          {languageOptions(draft.audioLanguage)}
        </Select>

        <Select
          className="w-full min-w-0"
          label="Subtitles"
          value={draft.subtitleMode}
          onChange={(event) => change({ subtitleMode: event.target.value as SubtitleMode })}
        >
          {SUBTITLE_MODES.map((mode) => (
            <option key={mode.value} value={mode.value}>
              {mode.label}
            </option>
          ))}
        </Select>

        {draft.subtitleMode !== 'Off' && (
          <Select
          className="w-full min-w-0"
            label="Subtitle language"
            value={draft.subtitleLanguage ?? ''}
            onChange={(event) => change({ subtitleLanguage: event.target.value || null })}
            hint="A title without subtitles in this language shows none."
          >
            <option value="">The same as the audio language</option>
            {languageOptions(draft.subtitleLanguage)}
          </Select>
        )}
      </div>

      <Checkbox
        label="Play the next episode automatically"
        hint="A card with a ten-second countdown appears at the end of an episode; you can cancel it."
        checked={draft.autoplayNext}
        onChange={(event) => change({ autoplayNext: event.target.checked })}
      />

      {save.isError && (
        <Alert tone="danger">{errorMessage(save.error, 'Your playback settings could not be saved.')}</Alert>
      )}
      {justSaved && (
        <p role="status" className="text-sm text-success">
          Saved.
        </p>
      )}

      <Button type="submit" loading={save.isPending}>
        Save
      </Button>
    </form>
  )
}
