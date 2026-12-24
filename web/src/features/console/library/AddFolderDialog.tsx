import { useState, type FormEvent } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryRoot } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Checkbox } from '@/ui/Checkbox'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'
import { TextField } from '@/ui/TextField'
import { FOLDER_KEYS, useInvalidateFolders } from './folderQueries'

/**
 * Adds a folder Cinomni will only ever read. The folders under the adoption base are offered as a
 * shortcut, because in a container they are the only ones it can see; any other path can still be
 * typed, and the server's answer to it is shown as it is, next to the field.
 */
export function AddFolderDialog({
  open,
  onClose,
  onAdded,
}: {
  open: boolean
  onClose: () => void
  onAdded: (root: LibraryRoot) => void
}) {
  return (
    <Modal open={open} onClose={onClose} title="Add a folder">
      {/* Mounted only while open, so a second visit starts from an empty form. */}
      {open && <AddFolderForm onClose={onClose} onAdded={onAdded} />}
    </Modal>
  )
}

function AddFolderForm({ onClose, onAdded }: { onClose: () => void; onAdded: (root: LibraryRoot) => void }) {
  const invalidate = useInvalidateFolders()
  const [path, setPath] = useState('')
  const [name, setName] = useState('')
  const [autoAdopt, setAutoAdopt] = useState(false)

  const suggestions = useQuery({
    queryKey: [...FOLDER_KEYS.all, 'suggestions'],
    queryFn: () => libraryFoldersApi.suggestions(),
  })

  const add = useMutation({
    mutationFn: () => libraryFoldersApi.addRoot({ name: name.trim() || null, path: path.trim(), autoAdopt }),
    onSuccess: (root) => {
      void invalidate()
      onAdded(root)
      onClose()
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    if (path.trim()) add.mutate()
  }

  return (
    <form onSubmit={submit} className="space-y-4">
      <p className="text-sm text-muted">
        Point Cinomni at a folder that already holds films or series. It reads the folder and never changes it:
        no file is moved, renamed, written or deleted.
      </p>

      <section aria-labelledby="folder-suggestions" className="space-y-2">
        <h3 id="folder-suggestions" className="text-meta font-medium text-muted">
          Folders Cinomni can see
        </h3>
        {suggestions.isPending ? (
          <LoadingBlock size="sm" label="Looking for folders" />
        ) : suggestions.isError ? (
          <p className="text-sm text-muted">The list could not be loaded. Type the path below instead.</p>
        ) : suggestions.data.folders.length === 0 ? (
          <p className="text-sm text-muted">
            There is nothing under {suggestions.data.adoptionBase}. In a container, mount your media folder
            read-only there (see the guide to adopting an existing library), or type the path below.
          </p>
        ) : (
          <ul className="max-h-44 space-y-1 overflow-y-auto">
            {suggestions.data.folders.map((folder) => (
              <li key={folder.path}>
                <button
                  type="button"
                  disabled={folder.added || folder.problem !== null}
                  onClick={() => {
                    setPath(folder.path)
                    if (!name.trim()) setName(folder.name)
                  }}
                  className="flex w-full items-center justify-between gap-3 rounded-control px-3 py-2 text-left hover:bg-hover disabled:cursor-not-allowed disabled:opacity-60 disabled:hover:bg-transparent"
                >
                  <span className="min-w-0">
                    <span className="block truncate text-card text-fg">{folder.name}</span>
                    <span className="block truncate font-mono text-xs text-faint">{folder.path}</span>
                    {folder.problem && <span className="block text-xs text-muted">{folder.problem.message}</span>}
                  </span>
                  {folder.added && <Badge>Added</Badge>}
                </button>
              </li>
            ))}
          </ul>
        )}
      </section>

      <TextField
        label="Path of the folder"
        value={path}
        onChange={(event) => {
          setPath(event.target.value)
          add.reset()
        }}
        placeholder="/media/Films"
        hint="The whole path, as the server sees it."
        autoComplete="off"
        spellCheck={false}
        className="font-mono"
        aria-invalid={add.isError || undefined}
      />
      <TextField
        label="Name (optional)"
        value={name}
        onChange={(event) => setName(event.target.value)}
        placeholder="Films"
        autoComplete="off"
      />
      <Checkbox
        label="Add new files automatically"
        hint="Later scans add the files they are sure about. The first scan only proposes. Doubtful files always wait for you."
        checked={autoAdopt}
        onChange={(event) => setAutoAdopt(event.target.checked)}
      />

      {add.isError && <Alert tone="danger">{errorMessage(add.error, 'The folder could not be added.')}</Alert>}

      <div className="flex justify-end gap-2">
        <Button type="button" variant="ghost" onClick={onClose} disabled={add.isPending}>
          Cancel
        </Button>
        <Button type="submit" loading={add.isPending} disabled={!path.trim()}>
          Add folder
        </Button>
      </div>
    </form>
  )
}
