import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type {
  LibraryAssignRequest,
  LibraryFile,
  LibraryFileCandidate,
  LibraryFileKind,
  MetadataCandidate,
} from '@/api/types'
import { SearchFailure } from '@/features/add/SearchFailure'
import { SearchForm } from '@/features/add/SearchForm'
import { useMetadataSearch } from '@/features/add/useMetadataSearch'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Checkbox } from '@/ui/Checkbox'
import { Disclosure } from '@/ui/Disclosure'
import { Modal } from '@/ui/Modal'
import { Segmented } from '@/ui/Segmented'
import { TextField } from '@/ui/TextField'
import { episodeCodeOf, parseEpisodeList } from './folderLabels'
import { useInvalidateFolders } from './folderQueries'

/** Which title the files are, in the terms the assign endpoint takes. */
type Choice = Pick<LibraryAssignRequest, 'workId' | 'provider' | 'externalId' | 'title' | 'year'> & {
  kind: LibraryFileKind
}

function Poster({ url, title }: { url: string | null; title: string }) {
  return url ? (
    <img src={url} alt="" loading="lazy" className="h-20 w-14 shrink-0 rounded-sm bg-elevated object-cover" />
  ) : (
    <div
      aria-hidden="true"
      className="grid h-20 w-14 shrink-0 place-items-center rounded-sm bg-elevated px-1 text-center text-[0.6rem] leading-tight text-faint"
    >
      {title.slice(0, 24)}
    </div>
  )
}

function CandidateCard({
  title,
  year,
  provider,
  overview,
  posterUrl,
  inLibrary,
  busy,
  onUse,
}: {
  title: string
  year: number | null
  provider: string | null
  overview: string | null
  posterUrl: string | null
  inLibrary: boolean
  busy: boolean
  onUse: () => void
}) {
  return (
    <li className="flex gap-3 rounded-control bg-surface p-3">
      <Poster url={posterUrl} title={title} />
      <div className="min-w-0 flex-1">
        <p className="flex flex-wrap items-center gap-2">
          <span className="font-medium text-fg">{title}</span>
          <span className="text-sm text-faint">{year ?? '—'}</span>
          {provider && <Badge tone="accent">{provider}</Badge>}
          {inLibrary && <Badge tone="success">In library</Badge>}
        </p>
        {overview && <p className="mt-1 line-clamp-2 text-sm text-muted">{overview}</p>}
      </div>
      <Button size="sm" variant="subtle" className="self-center" disabled={busy} onClick={onUse} aria-label={`Use ${title}`}>
        Use this
      </Button>
    </li>
  )
}

function fromFileCandidate(candidate: LibraryFileCandidate): Choice {
  return candidate.workId
    ? { kind: candidate.kind, workId: candidate.workId }
    : { kind: candidate.kind, provider: candidate.provider, externalId: candidate.externalId }
}

function fromSearch(candidate: MetadataCandidate): Choice {
  return { kind: candidate.kind === 'Series' ? 'Series' : 'Movie', provider: candidate.provider, externalId: candidate.externalId }
}

/**
 * Says what one or several files are. For a single episode file the season and episodes can be corrected
 * as well. Choosing only proposes the identity (the file then waits as ready to add) unless the box to
 * add it right away is ticked; either way the choice is kept through every later scan.
 */
export function CorrectMatchDialog({ files, onClose }: { files: LibraryFile[]; onClose: () => void }) {
  return (
    <Modal
      open={files.length > 0}
      onClose={onClose}
      title={files.length === 1 ? 'What is this file?' : `What are these ${files.length} files?`}
      className="max-w-2xl"
    >
      {files.length > 0 && <CorrectForm files={files} onClose={onClose} />}
    </Modal>
  )
}

function CorrectForm({ files, onClose }: { files: LibraryFile[]; onClose: () => void }) {
  const invalidate = useInvalidateFolders()
  const single = files.length === 1 ? files[0] : undefined
  const first = files[0]
  const [kind, setKind] = useState<LibraryFileKind>(first?.kind ?? 'Movie')
  const [season, setSeason] = useState(single?.season != null ? String(single.season) : '')
  const [episodes, setEpisodes] = useState(single && single.episodes.length > 0 ? single.episodes.join(', ') : '')
  const [adopt, setAdopt] = useState(false)
  const [typedTitle, setTypedTitle] = useState(first?.parsedTitle ?? '')
  const [typedYear, setTypedYear] = useState(first?.parsedYear != null ? String(first.parsedYear) : '')
  const [localError, setLocalError] = useState<string | null>(null)

  const assign = useMutation({
    mutationFn: (choice: Choice) => {
      const body: LibraryAssignRequest = { fileIds: files.map((file) => file.id), adopt, ...choice }
      if (choice.kind === 'Series' && single) {
        body.season = Number(season)
        body.episodes = parseEpisodeList(episodes)
      }
      return libraryFoldersApi.assign(body)
    },
    onSuccess: (result) => {
      void invalidate()
      if (result.skipped.length === 0) onClose()
    },
  })

  function use(choice: Choice) {
    setLocalError(null)
    if (choice.kind === 'Series' && single) {
      if (!/^\d{1,4}$/.test(season) || !parseEpisodeList(episodes)) {
        setLocalError('Give the season as a number and the episodes as numbers or ranges, such as 3 or 1-2.')
        return
      }
    }
    assign.mutate(choice)
  }

  const candidates = files.length === 1 ? (single?.candidates ?? []) : []
  const code = single ? episodeCodeOf(single) : null

  return (
    <div className="space-y-4">
      <div className="space-y-1 text-sm">
        {files.length === 1 && single ? (
          <>
            <p className="break-all font-mono text-xs text-muted">{single.path}</p>
            <p className="text-muted">
              Read from the name: {single.parsedTitle ?? 'no title'}
              {single.parsedYear ? ` (${single.parsedYear})` : ''}
              {code ? `, ${code}` : ''}
            </p>
          </>
        ) : (
          <p className="text-muted">The title you choose applies to all {files.length} files.</p>
        )}
      </div>

      <Segmented
        label="It is a"
        options={[
          { value: 'Movie', label: 'Film' },
          { value: 'Series', label: 'Series' },
        ]}
        value={kind}
        onChange={(value) => setKind(value === 'Series' ? 'Series' : 'Movie')}
      />

      {kind === 'Series' && single && (
        <div className="grid gap-3 sm:grid-cols-2">
          <TextField
            label="Season"
            inputMode="numeric"
            value={season}
            onChange={(event) => setSeason(event.target.value.replace(/\D/g, '').slice(0, 4))}
            hint="0 is the specials."
          />
          <TextField
            label="Episodes in this file"
            value={episodes}
            onChange={(event) => setEpisodes(event.target.value)}
            placeholder="3 or 1-2"
            hint="One file can hold several episodes."
          />
        </div>
      )}

      {candidates.length > 0 && (
        <section aria-labelledby="found-heading" className="space-y-2">
          <h3 id="found-heading" className="text-meta font-medium text-muted">
            What Cinomni found
          </h3>
          <ul className="space-y-2">
            {candidates.map((candidate) => (
              <CandidateCard
                key={`${candidate.provider}-${candidate.externalId}-${candidate.workId ?? ''}`}
                title={candidate.title}
                year={candidate.year}
                provider={candidate.provider}
                overview={candidate.overview}
                posterUrl={candidate.posterUrl}
                inLibrary={candidate.workId !== null}
                busy={assign.isPending}
                onUse={() => use(fromFileCandidate(candidate))}
              />
            ))}
          </ul>
        </section>
      )}

      <section aria-labelledby="search-heading" className="space-y-2">
        <h3 id="search-heading" className="text-meta font-medium text-muted">
          Search for the title
        </h3>
        {/* Keyed by kind: the search hook fixes the kind it asks the providers for when it is created. */}
        <TitleSearch
          key={kind}
          kind={kind}
          initialTerm={first?.parsedTitle ?? ''}
          busy={assign.isPending}
          onUse={(candidate) => use(fromSearch(candidate))}
        />
      </section>

      {kind === 'Movie' && (
        <Disclosure title="Use a name you type" hint="When no provider knows the film" className="border-b">
          <div className="space-y-3">
            <p className="text-sm text-muted">
              The film is added with this title and year, without artwork or details from a provider.
            </p>
            <div className="grid gap-3 sm:grid-cols-[1fr_7rem]">
              <TextField label="Title" value={typedTitle} onChange={(event) => setTypedTitle(event.target.value)} />
              <TextField
                label="Year"
                inputMode="numeric"
                value={typedYear}
                onChange={(event) => setTypedYear(event.target.value.replace(/\D/g, '').slice(0, 4))}
              />
            </div>
            <Button
              size="sm"
              variant="subtle"
              disabled={!typedTitle.trim() || assign.isPending}
              onClick={() => use({ kind: 'Movie', title: typedTitle.trim(), year: typedYear ? Number(typedYear) : null })}
            >
              Use this name
            </Button>
          </div>
        </Disclosure>
      )}

      <Checkbox
        label="Add to the library right away"
        hint="Otherwise the file waits as ready to add, and you add it with the others."
        checked={adopt}
        onChange={(event) => setAdopt(event.target.checked)}
      />

      {localError && <Alert tone="danger">{localError}</Alert>}
      {assign.isError && <Alert tone="danger">{errorMessage(assign.error, 'The choice could not be saved.')}</Alert>}
      {assign.isSuccess && assign.data.skipped.length > 0 && (
        <Alert tone="warning" title="Some files were left as they were">
          <ul className="list-disc pl-5">
            {assign.data.skipped.map((skipped) => (
              <li key={skipped.fileId}>{skipped.message}</li>
            ))}
          </ul>
        </Alert>
      )}

      <div className="flex justify-end">
        <Button variant="ghost" onClick={onClose}>
          {assign.isSuccess ? 'Close' : 'Cancel'}
        </Button>
      </div>
    </div>
  )
}

function TitleSearch({
  kind,
  initialTerm,
  busy,
  onUse,
}: {
  kind: LibraryFileKind
  initialTerm: string
  busy: boolean
  onUse: (candidate: MetadataCandidate) => void
}) {
  const search = useMetadataSearch(kind, initialTerm)
  return (
    <div>
      <SearchForm
        term={search.term}
        onTermChange={search.setTerm}
        year={search.year}
        onYearChange={search.setYear}
        onSubmit={search.submit}
        isSearching={search.isPending}
      />
      {search.isError ? (
        <SearchFailure error={search.error} isAdministrator />
      ) : search.candidates && search.candidates.length === 0 ? (
        <p className="text-sm text-muted">Nothing matched. Try fewer words, or leave the year out.</p>
      ) : (
        search.candidates && (
          <ul className="space-y-2">
            {search.candidates.slice(0, 8).map((candidate) => (
              <CandidateCard
                key={`${candidate.provider}-${candidate.externalId}`}
                title={candidate.title}
                year={candidate.year}
                provider={candidate.provider}
                overview={candidate.overview}
                posterUrl={candidate.posterUrl}
                inLibrary={false}
                busy={busy}
                onUse={() => onUse(candidate)}
              />
            ))}
          </ul>
        )
      )}
    </div>
  )
}
