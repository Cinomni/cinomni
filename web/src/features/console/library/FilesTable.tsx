import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryActionResult, LibraryFile, LibraryFileState, LibraryRoot } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatBytes } from '@/lib/format'
import { useMediaQuery } from '@/lib/useMediaQuery'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { DataTable, type Column } from '@/ui/DataTable'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { SearchIcon } from '@/ui/icons'
import { AdoptDialog, type AdoptScope } from './AdoptDialog'
import { CorrectMatchDialog } from './CorrectMatchDialog'
import {
  FILE_STATES,
  STATE_LABEL,
  STATE_TONE,
  countOf,
  duplicateText,
  episodeCodeOf,
  isActiveScan,
  reasonText,
} from './folderLabels'
import { FOLDER_KEYS, useInvalidateFolders } from './folderQueries'

const PAGE_SIZE = 50

type Notice = { tone: 'success' | 'warning'; text: string; skipped: string[] }

function summarize(verb: string, result: LibraryActionResult): Notice {
  const skipped = result.skipped.map((file) => file.message)
  return {
    tone: skipped.length > 0 ? 'warning' : 'success',
    text:
      result.accepted > 0
        ? `${verb} ${result.accepted} file${result.accepted === 1 ? '' : 's'}.`
        : 'Nothing was changed.',
    skipped: [...new Set(skipped)],
  }
}

/** What a file was understood as: the title it is believed to be, how sure, and what the name said. */
function Understood({ file }: { file: LibraryFile }) {
  const code = episodeCodeOf(file)
  const match = file.match
  return (
    <div className="min-w-0 max-w-[16rem] space-y-0.5 whitespace-normal [overflow-wrap:anywhere]">
      {match ? (
        <p className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
          <span className="font-medium text-fg" title={match.title}>
            {match.title}
          </span>
          {match.year && <span className="text-faint">{match.year}</span>}
          {code && <span className="font-mono text-xs text-muted">{code}</span>}
          {match.locked && <Badge tone="accent">Chosen by you</Badge>}
          {!match.locked && match.confidence === 'High' && <Badge tone="success">Sure</Badge>}
          {!match.locked && match.confidence === 'Low' && <Badge tone="warning">Not sure</Badge>}
        </p>
      ) : (
        <p className="text-muted" title={file.parsedTitle ?? undefined}>
          {file.parsedTitle ?? 'Unknown'}
          {file.parsedYear ? ` (${file.parsedYear})` : ''}
          {code && <span className="ml-2 font-mono text-xs">{code}</span>}
        </p>
      )}
      <p className="text-xs text-faint">
        {file.kind === 'Series' ? 'Series' : 'Film'}
        {file.edition ? ` · ${file.edition}` : ''}
        {file.video?.height ? ` · ${file.video.height}p` : ''}
        {' · '}
        {formatBytes(file.size)}
      </p>
    </div>
  )
}

function Status({ file }: { file: LibraryFile }) {
  const original = file.duplicate
  // Another folder's path means nothing here without the folder's name.
  const elsewhere = original?.ofRootId != null && original.ofRootId !== file.rootId && original.ofFolder
  const reason = original
    ? `${duplicateText(original.kind)} ${original.ofPath ?? 'another file'}${elsewhere ? ` in ${original.ofFolder}` : ''}`
    : reasonText(file)
  return (
    <div className="space-y-0.5">
      <Badge tone={STATE_TONE[file.state]}>{STATE_LABEL[file.state]}</Badge>
      {reason && <p className="max-w-xs whitespace-normal break-words text-xs text-muted">{reason}</p>}
    </div>
  )
}

/**
 * The files of one folder, with what each was understood as and the actions that apply to it. The
 * filter chips double as the summary by state: each shows how many files are in it.
 */
export function FilesTable({ root }: { root: LibraryRoot }) {
  const invalidate = useInvalidateFolders()
  const [state, setState] = useState<LibraryFileState | null>(null)
  const [text, setText] = useState('')
  const [debounced, setDebounced] = useState('')
  const [offset, setOffset] = useState(0)
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set())
  const [correcting, setCorrecting] = useState<LibraryFile[]>([])
  const [adopting, setAdopting] = useState<AdoptScope | null>(null)
  const [notice, setNotice] = useState<Notice | null>(null)
  // A table this wide cannot be read on a phone, and its state and actions would sit out of sight.
  const narrow = useMediaQuery('(max-width: 639px)')

  useEffect(() => {
    const handle = setTimeout(() => {
      setDebounced(text)
      setOffset(0)
    }, 300)
    return () => clearTimeout(handle)
  }, [text])

  // A different folder is a different table: nothing selected in one should be acted on from another.
  const lastRoot = useRef(root.id)
  useEffect(() => {
    if (lastRoot.current === root.id) return
    lastRoot.current = root.id
    setState(null)
    setText('')
    setDebounced('')
    setOffset(0)
    setSelected(new Set())
    setNotice(null)
  }, [root.id])

  const working = isActiveScan(root.lastScan) || root.counts.adopting > 0
  // The counts are part of the key: whenever a scan or an adoption moves a file between states the table
  // is asked again, instead of showing the page it fetched before the scan had found anything.
  const version = FILE_STATES.map((s) => countOf(root.counts, s)).join('.')
  const files = useQuery({
    queryKey: [...FOLDER_KEYS.files, root.id, state, debounced, offset, version],
    queryFn: ({ signal }) =>
      libraryFoldersApi.files(
        { rootId: root.id, states: state ? [state] : undefined, text: debounced, offset, limit: PAGE_SIZE },
        signal,
      ),
    refetchInterval: working ? 3_000 : false,
    placeholderData: (previous) => previous,
  })

  const act = useMutation({
    mutationFn: ({ run }: { run: () => Promise<LibraryActionResult>; verb: string }) => run(),
    onSuccess: (result, { verb }) => {
      setNotice(summarize(verb, result))
      setSelected(new Set())
      void invalidate()
    },
    onError: (error) => setNotice({ tone: 'warning', text: errorMessage(error), skipped: [] }),
  })

  const rows = files.data?.items ?? []
  const total = files.data?.total ?? 0
  const selectedFiles = rows.filter((file) => selected.has(file.id))
  const allSelected = rows.length > 0 && rows.every((file) => selected.has(file.id))

  function toggle(id: string, on: boolean) {
    setSelected((current) => {
      const next = new Set(current)
      if (on) next.add(id)
      else next.delete(id)
      return next
    })
  }

  function run(verb: string, task: () => Promise<LibraryActionResult>) {
    act.mutate({ run: task, verb })
  }

  const columns: Column<LibraryFile>[] = [
    {
      key: 'select',
      header: 'Select',
      srOnlyHeader: true,
      width: '2.5rem',
      render: (file) => (
        <input
          type="checkbox"
          aria-label={`Select ${file.path}`}
          checked={selected.has(file.id)}
          onChange={(event) => toggle(file.id, event.target.checked)}
          className="size-4 accent-[var(--color-accent)]"
        />
      ),
    },
    {
      key: 'path',
      header: 'File',
      width: '11rem',
      render: (file) => (
        <span className="block max-w-[11rem] truncate font-mono text-xs" title={file.path}>
          {file.path}
        </span>
      ),
    },
    { key: 'understood', header: 'Understood as', width: '13rem', render: (file) => <Understood file={file} /> },
    { key: 'state', header: 'State', width: '12rem', render: (file) => <Status file={file} /> },
    {
      key: 'actions',
      header: 'Actions',
      srOnlyHeader: true,
      width: '10rem',
      render: (file) => <RowActions file={file} onCorrect={() => setCorrecting([file])} onRun={run} />,
    },
  ]

  return (
    <section aria-labelledby="files-heading" className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h3 id="files-heading" className="text-section text-fg">
          Files
        </h3>
        <Button
          size="sm"
          disabled={root.counts.matched === 0 || root.removing}
          onClick={() => setAdopting({ kind: 'matched', count: root.counts.matched })}
        >
          {root.counts.matched > 0
            ? `Add ${root.counts.matched} ready file${root.counts.matched === 1 ? '' : 's'}`
            : 'Nothing ready to add'}
        </Button>
      </div>

      <div role="group" aria-label="Filter by state" className="flex flex-wrap gap-1.5">
        <FilterChip active={state === null} onClick={() => { setState(null); setOffset(0) }} label="All" />
        {FILE_STATES.map((s) => (
          <FilterChip
            key={s}
            active={state === s}
            label={STATE_LABEL[s]}
            count={countOf(root.counts, s)}
            onClick={() => { setState(s); setOffset(0) }}
          />
        ))}
      </div>

      <div className="flex items-center gap-2 rounded-control border border-line bg-surface px-3 focus-within:border-accent">
        <SearchIcon className="size-4 text-faint" />
        <input
          value={text}
          onChange={(event) => setText(event.target.value)}
          placeholder="Search by file name"
          aria-label="Search files"
          className="h-10 flex-1 bg-transparent text-fg placeholder:text-faint focus:outline-none"
        />
      </div>

      {notice && (
        <Alert tone={notice.tone}>
          {notice.text}
          {notice.skipped.length > 0 && (
            <ul className="mt-1 list-disc pl-5">
              {notice.skipped.map((message) => (
                <li key={message}>{message}</li>
              ))}
            </ul>
          )}
        </Alert>
      )}

      {selected.size > 0 && (
        <div role="region" aria-label="Selected files" className="flex flex-wrap items-center gap-2 rounded-control bg-surface p-2">
          <span className="px-2 text-sm text-fg">{selected.size} selected</span>
          <Button size="sm" onClick={() => setAdopting({ kind: 'selected', fileIds: [...selected] })}>
            Add to library
          </Button>
          <Button size="sm" variant="subtle" onClick={() => setCorrecting(selectedFiles)}>
            Set title
          </Button>
          <Button size="sm" variant="subtle" disabled={act.isPending} onClick={() => run('Identified again', () => libraryFoldersApi.matchAgain([...selected]))}>
            Match again
          </Button>
          <Button size="sm" variant="subtle" disabled={act.isPending} onClick={() => run('Left out', () => libraryFoldersApi.ignore([...selected]))}>
            Leave out
          </Button>
          <Button size="sm" variant="ghost" onClick={() => setSelected(new Set())}>
            Clear
          </Button>
        </div>
      )}

      {files.isPending ? (
        <DataTable columns={columns} rows={[]} rowKey={(file) => file.id} caption="Files of this folder" loading />
      ) : files.isError ? (
        <ErrorState title="The files could not be loaded" message={errorMessage(files.error)} onRetry={() => void files.refetch()} />
      ) : rows.length === 0 ? (
        <EmptyState
          title={debounced || state ? 'No file matches' : 'No files yet'}
          description={
            debounced || state
              ? 'Change the filter or the search to see more.'
              : root.lastScan?.state === 'Queued' || root.lastScan?.state === 'Running'
                ? 'The folder is being read. What is found shows up here.'
                : root.lastScan
                  ? 'The last scan found no video files in this folder.'
                  : 'Scan the folder to see what is in it.'
          }
        />
      ) : (
        <>
          <label className="flex items-center gap-2 text-sm text-muted">
            <input
              type="checkbox"
              checked={allSelected}
              onChange={(event) => setSelected(event.target.checked ? new Set(rows.map((file) => file.id)) : new Set())}
              className="size-4 accent-[var(--color-accent)]"
            />
            Select the {rows.length} files on this page
          </label>
          {narrow ? (
            <FileCards
              rows={rows}
              selected={selected}
              onToggle={toggle}
              onCorrect={(file) => setCorrecting([file])}
              onRun={run}
            />
          ) : (
            <DataTable columns={columns} rows={rows} rowKey={(file) => file.id} caption="Files of this folder and what each was understood as" />
          )}
          <div className="flex items-center justify-between text-sm text-muted">
            <span>
              {offset + 1}–{offset + rows.length} of {total}
            </span>
            <div className="flex gap-2">
              <Button size="sm" variant="subtle" disabled={offset === 0} onClick={() => setOffset(Math.max(0, offset - PAGE_SIZE))}>
                Previous
              </Button>
              <Button size="sm" variant="subtle" disabled={offset + PAGE_SIZE >= total} onClick={() => setOffset(offset + PAGE_SIZE)}>
                Next
              </Button>
            </div>
          </div>
        </>
      )}

      <CorrectMatchDialog files={correcting} onClose={() => setCorrecting([])} />
      <AdoptDialog
        root={root}
        scope={adopting}
        onClose={() => setAdopting(null)}
        onDone={(result) => {
          setNotice(summarize('Adding', result))
          setSelected(new Set())
        }}
      />
    </section>
  )
}

/** The same rows as the table, one card each, for a screen too narrow for five columns. */
function FileCards({
  rows,
  selected,
  onToggle,
  onCorrect,
  onRun,
}: {
  rows: readonly LibraryFile[]
  selected: ReadonlySet<string>
  onToggle: (id: string, on: boolean) => void
  onCorrect: (file: LibraryFile) => void
  onRun: (verb: string, task: () => Promise<LibraryActionResult>) => void
}) {
  return (
    <ul aria-label="Files of this folder and what each was understood as" className="space-y-2">
      {rows.map((file) => (
        <li key={file.id} className="space-y-2 rounded-control border border-line bg-surface p-3">
          <div className="flex items-start gap-2">
            <input
              type="checkbox"
              aria-label={`Select ${file.path}`}
              checked={selected.has(file.id)}
              onChange={(event) => onToggle(file.id, event.target.checked)}
              className="mt-0.5 size-4 shrink-0 accent-[var(--color-accent)]"
            />
            <span className="min-w-0 break-all font-mono text-xs" title={file.path}>
              {file.path}
            </span>
          </div>
          <Understood file={file} />
          <Status file={file} />
          <RowActions file={file} onCorrect={() => onCorrect(file)} onRun={onRun} align="start" />
        </li>
      ))}
    </ul>
  )
}

function FilterChip({ label, count, active, onClick }: { label: string; count?: number; active: boolean; onClick: () => void }) {
  return (
    <button
      type="button"
      aria-pressed={active}
      onClick={onClick}
      className={
        'rounded-full px-3 py-1 text-meta transition-colors ' +
        (active ? 'bg-accent/15 text-accent' : 'bg-elevated text-muted hover:text-fg')
      }
    >
      {label}
      {count !== undefined && <span className="ml-1.5 tabular-nums opacity-80">{count}</span>}
    </button>
  )
}

function RowActions({
  file,
  onCorrect,
  onRun,
  align = 'end',
}: {
  file: LibraryFile
  onCorrect: () => void
  onRun: (verb: string, task: () => Promise<LibraryActionResult>) => void
  align?: 'start' | 'end'
}) {
  const label = (action: string) => `${action} ${file.path}`
  const canCorrect = file.state !== 'Missing' && file.state !== 'Failed' && file.state !== 'Ignored'
  return (
    <div className={align === 'end' ? 'flex flex-wrap justify-end gap-1' : 'flex flex-wrap gap-1'}>
      {canCorrect && (
        <Button size="sm" variant="subtle" aria-label={label('Correct')} onClick={onCorrect}>
          Correct
        </Button>
      )}
      {file.state === 'Duplicate' && file.duplicate?.kind !== 'OtherEpisodes' && (
        <Button size="sm" variant="subtle" aria-label={label('Use this copy')} onClick={() => onRun('Switched', () => libraryFoldersApi.useCopy(file.id))}>
          Use this copy
        </Button>
      )}
      {file.state === 'NeedsReview' && file.reason && ['provider_unavailable', 'no_provider', 'match_requested'].includes(file.reason) && (
        <Button size="sm" variant="subtle" aria-label={label('Match again')} onClick={() => onRun('Identified again', () => libraryFoldersApi.matchAgain([file.id]))}>
          Match again
        </Button>
      )}
      {file.state === 'Ignored' ? (
        <Button size="sm" variant="subtle" aria-label={label('Take back')} onClick={() => onRun('Took back', () => libraryFoldersApi.restore([file.id]))}>
          Take back
        </Button>
      ) : file.state === 'Registered' || file.state === 'Adopting' ? null : (
        <Button size="sm" variant="ghost" aria-label={label(file.state === 'Missing' ? 'Forget' : 'Leave out')} onClick={() => onRun('Left out', () => libraryFoldersApi.ignore([file.id]))}>
          {file.state === 'Missing' ? 'Forget' : 'Leave out'}
        </Button>
      )}
    </div>
  )
}
