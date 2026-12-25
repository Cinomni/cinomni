import { useState } from 'react'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { cn } from '@/lib/cn'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { EmptyState } from '@/ui/EmptyState'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { PlusIcon, ServerIcon } from '@/ui/icons'
import { AddFolderDialog } from './library/AddFolderDialog'
import { FolderPanel } from './library/FolderPanel'
import { useConfirmLibrary, useLibraryRoots } from './library/folderQueries'

/**
 * Library folders: the media somebody already has. An administrator adds a folder, sees what Cinomni
 * believes each file is, corrects it, and only then lets the files into the library. Nothing here ever
 * changes the folder itself.
 */
export function LibraryFoldersPage() {
  const roots = useLibraryRoots()
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [adding, setAdding] = useState(false)

  const list = roots.data ?? []
  // Falls back to the first folder when none was picked, or the picked one was removed.
  const selected = list.find((root) => root.id === selectedId) ?? list.find((root) => root.kind === 'Adopted') ?? list[0]
  const blocked = list.find((root) => root.problem)

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="text-section text-fg">Library folders</h1>
          <p className="mt-1 max-w-2xl text-sm text-muted">
            Use films and series you already have, where they are. Cinomni reads them, shows what it believes
            each file is, and adds them to the library when you say so.
          </p>
        </div>
        <Button size="sm" icon={<PlusIcon className="size-4" />} onClick={() => setAdding(true)}>
          Add folder
        </Button>
      </div>

      {roots.isPending ? (
        <LoadingBlock label="Loading the folders" />
      ) : roots.isError ? (
        <ErrorState title="The folders could not be loaded" message={errorMessage(roots.error)} onRetry={() => void roots.refetch()} />
      ) : !selected ? (
        <EmptyState icon={<ServerIcon />} title="No folders yet" description="Add the folder that holds your films or series." />
      ) : (
        <>
          {blocked?.problem && (
            <Alert tone="danger" title="Nothing is written to the library">
              <p>{blocked.problem.message}</p>
              <p>
                Imports wait until this is corrected. The last library that was in use is{' '}
                <span className="break-all font-mono">{blocked.path}</span>.
              </p>
              {blocked.problem.canConfirm && <ConfirmLibrary />}
            </Alert>
          )}
          {!list.some((root) => root.kind === 'Adopted') && (
            <Alert tone="info" title="No folder of your own yet">
              This is Cinomni's own library. Choose Add folder to use films and series you already have, where they
              are.
            </Alert>
          )}
          {list.length > 1 && (
            <nav aria-label="Library folders" className="flex flex-wrap gap-2">
              {list.map((root) => (
                <button
                  key={root.id}
                  type="button"
                  aria-current={root.id === selected.id ? 'true' : undefined}
                  onClick={() => setSelectedId(root.id)}
                  className={cn(
                    'flex items-center gap-2 rounded-control px-3 py-2 text-card transition-colors',
                    root.id === selected.id ? 'bg-hover text-fg' : 'bg-surface text-muted hover:text-fg',
                  )}
                >
                  {root.name}
                  {root.counts.needsReview > 0 && <Badge tone="warning">{root.counts.needsReview} to review</Badge>}
                  {root.counts.missing > 0 && <Badge tone="danger">{root.counts.missing} missing</Badge>}
                </button>
              ))}
            </nav>
          )}
          <FolderPanel key={selected.id} root={selected} onRemoved={() => setSelectedId(null)} />
        </>
      )}

      <AddFolderDialog open={adding} onClose={() => setAdding(false)} onAdded={(root) => setSelectedId(root.id)} />
    </div>
  )
}

/** For a library whose disk was replaced or that starts again elsewhere: only a person can tell that from a disk that is away. */
function ConfirmLibrary() {
  const [asking, setAsking] = useState(false)
  const confirm = useConfirmLibrary()

  return (
    <>
      <Button variant="subtle" className="mt-3" loading={confirm.isPending} onClick={() => setAsking(true)}>
        Use the configured folder as the library
      </Button>
      {confirm.isError && <p className="mt-2">{errorMessage(confirm.error, 'The folder could not be confirmed.')}</p>}
      <Modal open={asking} onClose={() => setAsking(false)} title="Use the configured folder as the library?">
        <div className="space-y-4 text-sm text-muted">
          <p>
            Only do this if the library really is in the folder of the server’s configuration now. If its disk is just not
            mounted, mount it instead: imports then go on by themselves.
          </p>
          <p>
            Afterwards new imports go to that folder, and titles whose files are not in it show as missing. No file is
            deleted.
          </p>
          <div className="flex flex-wrap justify-end gap-2">
            <Button variant="ghost" onClick={() => setAsking(false)}>
              Cancel
            </Button>
            <Button
              onClick={() => {
                setAsking(false)
                confirm.mutate()
              }}
            >
              Use this folder
            </Button>
          </div>
        </div>
      </Modal>
    </>
  )
}
