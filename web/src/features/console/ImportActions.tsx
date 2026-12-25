import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { catalogApi, importsApi } from '@/api/endpoints'
import type { ImportFileMatch, ImportJobSummary, RematchFile } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatEpisodeCode } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Checkbox } from '@/ui/Checkbox'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { Select } from '@/ui/Select'

/** Files not yet in the library: the ones an administrator can still say something about. */
export function openFiles(files: readonly ImportFileMatch[]): ImportFileMatch[] {
  return files.filter((file) => file.state !== 'Registered' && file.state !== 'AlreadyRegistered')
}

function useRefreshImports() {
  const queryClient = useQueryClient()
  return () => {
    for (const key of [['imports'], ['intents'], ['downloads'], ['attention']]) {
      void queryClient.invalidateQueries({ queryKey: key })
    }
  }
}

/**
 * The decisions an administrator can take on an import, offered only as far as the server says they are
 * legal (`job.actions`). Each is the same job, idempotent and audited on the server; nothing here
 * decides what is allowed.
 */
export function ImportActions({ job, files }: { job: ImportJobSummary; files: readonly ImportFileMatch[] }) {
  const refresh = useRefreshImports()
  const [dialog, setDialog] = useState<'rematch' | 'discard' | null>(null)
  const retry = useMutation({ mutationFn: () => importsApi.retry(job.id), onSuccess: refresh })

  if (job.actions.length === 0) return null

  return (
    <div className="space-y-2">
      <div className="flex flex-wrap gap-2">
        {job.actions.includes('Retry') && (
          <Button size="sm" loading={retry.isPending} disabled={retry.isSuccess} onClick={() => retry.mutate()}>
            Retry now
          </Button>
        )}
        {job.actions.includes('Rematch') && (
          <Button size="sm" variant="subtle" onClick={() => setDialog('rematch')}>
            Say what the files are
          </Button>
        )}
        {job.actions.includes('Discard') && (
          <Button size="sm" variant="danger" onClick={() => setDialog('discard')}>
            Discard
          </Button>
        )}
      </div>
      {retry.isSuccess && (
        <p className="text-meta text-muted">Queued. The import tries again now; this view updates as it goes.</p>
      )}
      {retry.isError && <Alert tone="danger">{errorMessage(retry.error, 'The import could not be retried.')}</Alert>}

      {dialog === 'discard' && <DiscardDialog job={job} onClose={() => setDialog(null)} />}
      {dialog === 'rematch' && <RematchDialog job={job} files={openFiles(files)} onClose={() => setDialog(null)} />}
    </div>
  )
}

function DiscardDialog({ job, onClose }: { job: ImportJobSummary; onClose: () => void }) {
  const refresh = useRefreshImports()
  const [deleteFiles, setDeleteFiles] = useState(false)
  const discard = useMutation({
    mutationFn: () => importsApi.discard(job.id, deleteFiles),
    onSuccess: () => {
      refresh()
      onClose()
    },
  })

  return (
    <Modal open onClose={onClose} title="Discard this import">
      <div className="space-y-4">
        <p className="text-sm text-fg">
          The import is given up for good and its goal is told, so it looks for another release if it still
          wants one.
        </p>
        <Checkbox
          label="Also delete the downloaded files"
          checked={deleteFiles}
          onChange={(event) => setDeleteFiles(event.target.checked)}
        />
        <Alert tone="warning">
          {deleteFiles
            ? 'The files are deleted from the download folder as soon as nothing is owed to the swarm: a torrent that is still seeding keeps them until it is done.'
            : 'The files stay in the download folder, where they can still be seeded or imported by hand.'}
        </Alert>
        {discard.isError && <Alert tone="danger">{errorMessage(discard.error, 'The import could not be discarded.')}</Alert>}
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose} disabled={discard.isPending}>
            Keep it
          </Button>
          <Button variant="danger" loading={discard.isPending} onClick={() => discard.mutate()}>
            Discard import
          </Button>
        </div>
      </div>
    </Modal>
  )
}

/** One file's answer: the film itself, or episodes of one season. Absent while nothing is chosen. */
type Choice = { kind: 'film' } | { kind: 'episodes'; season: number | null; episodeIds: string[] }

function RematchDialog({
  job,
  files,
  onClose,
}: {
  job: ImportJobSummary
  files: ImportFileMatch[]
  onClose: () => void
}) {
  const refresh = useRefreshImports()
  const work = useQuery({ queryKey: ['work', job.workId], queryFn: () => catalogApi.get(job.workId) })
  const isFilm = work.data?.kind === 'Movie'
  const [choices, setChoices] = useState<Record<number, Choice>>({})

  const rematch = useMutation({
    mutationFn: () => {
      const body: RematchFile[] = []
      for (const [seq, choice] of Object.entries(choices)) {
        if (choice.kind === 'film') body.push({ seq: Number(seq), unitIds: [job.workId] })
        else if (choice.episodeIds.length > 0) body.push({ seq: Number(seq), unitIds: choice.episodeIds })
      }
      return importsApi.rematch(job.id, body)
    },
    onSuccess: () => {
      refresh()
      onClose()
    },
  })

  const ready = Object.values(choices).some((choice) => choice.kind === 'film' || choice.episodeIds.length > 0)

  return (
    <Modal open onClose={onClose} title="Say what the files are" className="max-w-2xl">
      <div className="space-y-4">
        <p className="text-sm text-muted">
          A file name could not say what a file is. Choose it here and it is imported as that; files you leave
          alone keep what was made of them.
        </p>
        {work.isPending ? (
          <LoadingBlock size="sm" label="Loading the title" />
        ) : work.isError ? (
          <Alert tone="danger">{errorMessage(work.error, 'The title could not be read.')}</Alert>
        ) : files.length === 0 ? (
          <Alert tone="info">Every file of this import is in the library already.</Alert>
        ) : (
          <ul className="max-h-[50vh] space-y-3 overflow-y-auto pr-1">
            {files.map((file) => (
              <li key={file.seq} className="space-y-2 rounded-panel bg-surface p-3">
                <p className="break-all font-mono text-xs text-fg" title={file.sourcePath}>
                  {file.sourcePath}
                </p>
                {file.reason && <p className="text-meta text-muted">{file.reason}</p>}
                {isFilm ? (
                  <Checkbox
                    label={`This is “${work.data.title}”`}
                    checked={choices[file.seq]?.kind === 'film'}
                    onChange={(event) =>
                      setChoices((current) => {
                        const next = { ...current }
                        if (event.target.checked) next[file.seq] = { kind: 'film' }
                        else delete next[file.seq]
                        return next
                      })
                    }
                  />
                ) : (
                  <EpisodePicker
                    workId={job.workId}
                    file={file}
                    choice={choices[file.seq]}
                    onChange={(choice) => setChoices((current) => ({ ...current, [file.seq]: choice }))}
                  />
                )}
              </li>
            ))}
          </ul>
        )}
        {rematch.isError && <Alert tone="danger">{errorMessage(rematch.error, 'The files could not be matched.')}</Alert>}
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose} disabled={rematch.isPending}>
            Cancel
          </Button>
          <Button loading={rematch.isPending} disabled={!ready} onClick={() => rematch.mutate()}>
            Import as chosen
          </Button>
        </div>
      </div>
    </Modal>
  )
}

function EpisodePicker({
  workId,
  file,
  choice,
  onChange,
}: {
  workId: string
  file: ImportFileMatch
  choice: Choice | undefined
  onChange: (choice: Choice) => void
}) {
  const seasons = useQuery({ queryKey: ['work', workId, 'seasons'], queryFn: () => catalogApi.seasons(workId) })
  const season = choice?.kind === 'episodes' ? choice.season : null
  const episodes = useQuery({
    queryKey: ['work', workId, 'season', season, 'episodes'],
    queryFn: () => catalogApi.episodes(workId, season ?? 0),
    enabled: season !== null,
  })
  const picked = choice?.kind === 'episodes' ? choice.episodeIds : []

  if (seasons.isPending) return <LoadingBlock size="sm" label="Loading seasons" />
  if (seasons.isError) return <Alert tone="danger">{errorMessage(seasons.error, 'The seasons could not be read.')}</Alert>

  return (
    <div className="space-y-2">
      <Select
        label={`Season for file ${file.seq}`}
        value={season === null ? '' : String(season)}
        onChange={(event) =>
          onChange({
            kind: 'episodes',
            season: event.target.value === '' ? null : Number(event.target.value),
            episodeIds: [],
          })
        }
      >
        <option value="">Not chosen</option>
        {seasons.data.map((candidate) => (
          <option key={candidate.id} value={candidate.number}>
            {candidate.number === 0 ? 'Specials' : `Season ${candidate.number}`}
          </option>
        ))}
      </Select>
      {season !== null &&
        (episodes.isPending ? (
          <LoadingBlock size="sm" label="Loading episodes" />
        ) : episodes.isError ? (
          <Alert tone="danger">{errorMessage(episodes.error, 'The episodes could not be read.')}</Alert>
        ) : (
          <fieldset className="grid gap-1 sm:grid-cols-2">
            <legend className="mb-1 text-meta text-muted">Episodes in this file</legend>
            {episodes.data.map((episode) => (
              <Checkbox
                key={episode.id}
                label={`${formatEpisodeCode(episode.seasonNumber, episode.number)}${episode.title ? ` · ${episode.title}` : ''}`}
                checked={picked.includes(episode.id)}
                onChange={(event) =>
                  onChange({
                    kind: 'episodes',
                    season,
                    episodeIds: event.target.checked
                      ? [...picked, episode.id]
                      : picked.filter((id) => id !== episode.id),
                  })
                }
              />
            ))}
          </fieldset>
        ))}
    </div>
  )
}
