import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { keepPreviousData, queryOptions, useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router'
import { catalogApi } from '@/api/endpoints'
import type { Work } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { StatusGlyph } from '@/components/media/MediaStatus'
import { PosterArt } from '@/components/media/MediaPoster'
import { CONSOLE_SECTIONS } from '@/features/console/ConsoleLayout'
import { SEARCH_DEBOUNCE_MS, useDebouncedValue } from '@/features/library/useLibraryPages'
import { useRecentWorks } from '@/features/library/useWorks'
import { cn } from '@/lib/cn'
import { workPath } from '@/lib/routes'
import { availabilityOf, availabilityWords, mediaStateFromAvailability } from '@/lib/status'
import { ArrowRightIcon, PlusIcon, SearchIcon } from '@/ui/icons'
import { Modal } from '@/ui/Modal'

/** How many library titles a query shows before the provider actions; more is a job for the library page. */
const MAX_LIBRARY_RESULTS = 8
/** How many of the newest titles an empty field suggests. */
const MAX_RECENT_RESULTS = 5

type ResultGroup = 'library' | 'add' | 'pages'

interface Result {
  id: string
  group: ResultGroup
  label: string
  hint?: string
  href: string
  work?: Work
}

const GROUP_LABEL: Record<ResultGroup, string> = {
  library: 'In your library',
  add: 'Find it online',
  pages: 'Go to',
}

interface Page {
  label: string
  href: string
  adminOnly?: boolean
}

const PAGES: readonly Page[] = [
  { label: 'Home', href: '/' },
  { label: 'Movies', href: '/movies' },
  { label: 'Series', href: '/series' },
  { label: 'Upcoming', href: '/calendar' },
  { label: 'Requests', href: '/requests' },
  { label: 'Watch history', href: '/history' },
  { label: 'Your account', href: '/account' },
  { label: 'Activity', href: '/activity', adminOnly: true },
  // Kept as a search alias: someone typing "downloads" is looking for the transfers, which Activity shows.
  { label: 'Activity › Downloads', href: '/activity', adminOnly: true },
  ...CONSOLE_SECTIONS.map((section) => ({
    label: `Administration › ${section.label}`,
    href: section.to,
    adminOnly: true,
  })),
]

/** Library matches, as the server orders them: titles that begin with the term, then any that hold it. */
function librarySearch(term: string) {
  return queryOptions({
    queryKey: ['works', 'search', term.toLowerCase()],
    queryFn: ({ signal }) => catalogApi.page({ q: term, sort: 'Relevance' }, 0, MAX_LIBRARY_RESULTS, signal),
  })
}

/** Everything on offer for a term, in order: library titles, then a provider search, then pages. */
function resultsFor(term: string, library: readonly Work[], isAdmin: boolean, canRequest: boolean): Result[] {
  const needle = term.toLowerCase()
  const libraryResults: Result[] = library.map((work) => ({
    id: `work-${work.id}`,
    group: 'library',
    label: work.title,
    hint: [work.year, work.kind === 'Series' ? 'Series' : 'Movie'].filter(Boolean).join(' · '),
    href: workPath(work),
    work,
  }))

  const verb = isAdmin ? 'Add' : 'Request'
  const query = encodeURIComponent(term)
  const addResults: Result[] =
    needle && canRequest
      ? [
          { id: 'add-movie', group: 'add', label: `${verb} a movie called “${term}”`, href: `/add?q=${query}` },
          { id: 'add-series', group: 'add', label: `${verb} a series called “${term}”`, href: `/add/series?q=${query}` },
        ]
      : []

  const pageResults: Result[] = PAGES.filter((page) => isAdmin || !page.adminOnly)
    .filter((page) => !needle || page.label.toLowerCase().includes(needle))
    .slice(0, needle ? 5 : 6)
    .map((page) => ({ id: `page-${page.href}`, group: 'pages', label: page.label, href: page.href }))

  return [...libraryResults, ...addResults, ...pageResults]
}

/**
 * The library's part of the results. The server is asked once typing pauses; until it answers, what it said
 * last still stands for the titles that also match what is typed now.
 */
function useLibraryResults(term: string) {
  const settled = useDebouncedValue(term, SEARCH_DEBOUNCE_MS)
  const recent = useRecentWorks()
  const found = useQuery({ ...librarySearch(settled), enabled: settled !== '', placeholderData: keepPreviousData })

  const isCurrent = settled === term && !found.isPlaceholderData
  const works = useMemo(() => {
    if (term === '') return (recent.data?.items ?? []).slice(0, MAX_RECENT_RESULTS)
    const items = found.data?.items ?? []
    return isCurrent ? items : items.filter((work) => work.title.toLowerCase().includes(term.toLowerCase()))
  }, [term, isCurrent, recent.data, found.data])

  return {
    works,
    isError: term === '' ? recent.isError : settled === term && found.isError,
    isSearching: term !== '' && (settled !== term || found.isPending || found.isPlaceholderData),
  }
}

/**
 * The global search: one field that answers "is it here, can I get it, where is that page". Library
 * titles come first and are marked with their state; the provider search is offered as an explicit
 * action rather than run on every keystroke, so typing never spends a metadata provider's rate limit;
 * pages and administration sections come last. Implements the combobox pattern: arrow keys move the
 * active option, Enter opens it, Escape closes the dialog.
 */
export function SearchOverlay({ open, onClose }: { open: boolean; onClose: () => void }) {
  return (
    <Modal open={open} onClose={onClose} title="Search" bare className="max-w-xl">
      {/* Mounted only while open, so every opening starts from an empty field. */}
      {open && <SearchPanel onClose={onClose} />}
    </Modal>
  )
}

function SearchPanel({ onClose }: { onClose: () => void }) {
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const { user } = useAuth()
  const isAdmin = user?.isAdministrator ?? false
  const canRequest = isAdmin || (user?.permissions?.canRequest ?? false)
  const listboxId = useId()
  const [input, setInput] = useState('')
  const term = input.trim()
  const [activeIndex, setActiveIndex] = useState(0)
  // Set while Enter waits for the answer; anything the viewer does next takes its place.
  const waitingEnter = useRef<symbol | null>(null)
  useEffect(() => () => void (waitingEnter.current = null), [])

  const library = useLibraryResults(term)
  const results = useMemo(
    () => resultsFor(term, library.works, isAdmin, canRequest),
    [term, library.works, isAdmin, canRequest],
  )

  const active = results[Math.min(activeIndex, results.length - 1)]

  function open(result: Result) {
    onClose()
    navigate(result.href)
  }

  function moveTo(index: number) {
    waitingEnter.current = null
    setActiveIndex(index)
  }

  /** Enter before the answer is in means the best match, not whatever happens to be first meanwhile. */
  async function openBestMatch() {
    const enter = Symbol('enter')
    waitingEnter.current = enter
    try {
      const page = await queryClient.fetchQuery(librarySearch(term))
      const best = resultsFor(term, page.items, isAdmin, canRequest)[0]
      if (waitingEnter.current === enter && best) open(best)
    } catch {
      // The panel says that the library could not be searched; the choice stays with the viewer.
    }
  }

  function onKeyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'Enter' && library.isSearching && activeIndex === 0) {
      event.preventDefault()
      void openBestMatch()
      return
    }
    if (results.length === 0) return
    if (event.key === 'ArrowDown') {
      event.preventDefault()
      moveTo((activeIndex + 1) % results.length)
    } else if (event.key === 'ArrowUp') {
      event.preventDefault()
      moveTo((activeIndex - 1 + results.length) % results.length)
    } else if (event.key === 'Enter' && active) {
      event.preventDefault()
      open(active)
    }
  }

  const groups = (['library', 'add', 'pages'] as const)
    .map((group) => ({ group, items: results.filter((result) => result.group === group) }))
    .filter(({ items }) => items.length > 0)

  return (
    <div className="flex max-h-[70vh] flex-col">
      <div className="flex items-center gap-3 border-b border-line-soft px-4">
        <SearchIcon className="size-5 shrink-0 text-muted" />
        <input
          autoFocus
          role="combobox"
          aria-label="Search titles and pages"
          aria-expanded={results.length > 0}
          aria-controls={listboxId}
          aria-activedescendant={active ? `${listboxId}-${active.id}` : undefined}
          aria-autocomplete="list"
          value={input}
          onChange={(event) => {
            setInput(event.target.value)
            moveTo(0)
          }}
          onKeyDown={onKeyDown}
          placeholder="Search your library, find a title, jump to a page"
          className="h-14 min-w-0 flex-1 bg-transparent text-body text-fg placeholder:text-faint focus:outline-none"
        />
        <kbd className="hidden rounded bg-elevated px-1.5 py-0.5 text-label text-faint sm:inline">Esc</kbd>
      </div>

      <div className="overflow-y-auto p-2">
        {library.isError && (
          <p role="status" className="px-3 py-2 text-meta text-muted">
            Your library could not be searched right now; pages are still available.
          </p>
        )}
        {library.isSearching && library.works.length === 0 && (
          // Or the request action below would read as "it is not here".
          <p role="status" className="px-3 py-2 text-meta text-muted">
            Searching your library…
          </p>
        )}
        {results.length === 0 ? (
          !library.isSearching && (
            <p className="px-3 py-8 text-center text-meta text-muted">Nothing matches “{term}”.</p>
          )
        ) : (
          <ul id={listboxId} role="listbox" aria-label="Results">
            {groups.map(({ group, items }) => (
              <li key={group} role="presentation" className="pb-2">
                <p id={`${listboxId}-${group}`} className="px-3 pb-1 pt-2 text-label uppercase text-faint">
                  {group === 'library' && !term ? 'Recently added' : GROUP_LABEL[group]}
                </p>
                <ul role="group" aria-labelledby={`${listboxId}-${group}`}>
                  {items.map((result) => (
                    <ResultOption
                      key={result.id}
                      id={`${listboxId}-${result.id}`}
                      result={result}
                      active={result === active}
                      onHover={() => setActiveIndex(results.indexOf(result))}
                      onChoose={() => open(result)}
                    />
                  ))}
                </ul>
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>
  )
}

function ResultOption({
  id,
  result,
  active,
  onHover,
  onChoose,
}: {
  id: string
  result: Result
  active: boolean
  onHover: () => void
  onChoose: () => void
}) {
  const work = result.work
  return (
    <li
      id={id}
      role="option"
      aria-selected={active}
      onMouseMove={onHover}
      // The option is operated from the combobox's keyboard handler; the click is the pointer path.
      onClick={onChoose}
      className={cn(
        'flex cursor-pointer items-center gap-3 rounded-control px-3 py-2',
        active ? 'bg-hover text-fg' : 'text-muted',
      )}
    >
      {work ? (
        <span className="h-12 w-8 shrink-0 overflow-hidden rounded-media bg-elevated">
          <PosterArt work={work} />
        </span>
      ) : (
        <span className="grid size-8 shrink-0 place-items-center text-faint">
          {result.group === 'add' ? <PlusIcon className="size-4" /> : <ArrowRightIcon className="size-4" />}
        </span>
      )}
      <span className="min-w-0 flex-1">
        <span className={cn('block truncate text-card', active ? 'text-fg' : 'text-fg/90')}>{result.label}</span>
        {result.hint && <span className="block truncate text-meta text-faint">{result.hint}</span>}
      </span>
      {work && (
        <span className="inline-flex shrink-0 items-center gap-1.5 text-meta text-faint">
          <StatusGlyph state={mediaStateFromAvailability[availabilityOf(work)]} />
          <span className="sr-only sm:not-sr-only">{availabilityWords(work).label}</span>
        </span>
      )}
    </li>
  )
}
