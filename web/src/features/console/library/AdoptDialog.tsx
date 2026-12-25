import { useMutation } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryActionResult, LibraryRoot } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Modal } from '@/ui/Modal'
import { useInvalidateFolders } from './folderQueries'

/** What a click on "Add" will do: either everything matched in a folder, or the files picked in the table. */
export type AdoptScope = { kind: 'matched'; count: number } | { kind: 'selected'; fileIds: string[] }

/**
 * The confirmation before files enter the library. It says both what will happen and what will not,
 * because the second half is the reason an administrator can say yes: the folder stays exactly as it is.
 */
export function AdoptDialog({
  root,
  scope,
  onClose,
  onDone,
}: {
  root: LibraryRoot
  scope: AdoptScope | null
  onClose: () => void
  onDone: (result: LibraryActionResult) => void
}) {
  const invalidate = useInvalidateFolders()
  const adopt = useMutation({
    mutationFn: (current: AdoptScope) =>
      libraryFoldersApi.adopt(current.kind === 'matched' ? { rootId: root.id } : { fileIds: current.fileIds }),
    onSuccess: (result) => {
      void invalidate()
      onDone(result)
      onClose()
    },
  })

  const count = scope?.kind === 'matched' ? scope.count : (scope?.fileIds.length ?? 0)
  const noun = `${count} file${count === 1 ? '' : 's'}`

  return (
    <Modal open={scope !== null} onClose={onClose} title="Add to the library?">
      {scope && (
        <div className="space-y-3 text-sm">
          <p className="text-fg">
            {scope.kind === 'matched'
              ? `Add the ${noun} Cinomni identified with confidence in ${root.name}.`
              : `Add the ${noun} you selected in ${root.name}.`}
          </p>
          <div className="grid gap-3 sm:grid-cols-2">
            <div className="space-y-1">
              <p className="text-meta font-medium text-success">What will happen</p>
              <ul className="list-disc space-y-1 pl-5 text-muted">
                <li>Their titles are created in the catalogue, not monitored.</li>
                <li>Artwork and episode lists are fetched from the metadata provider.</li>
                <li>The files become playable from where they are.</li>
              </ul>
            </div>
            <div className="space-y-1">
              <p className="text-meta font-medium text-danger">What will not</p>
              <ul className="list-disc space-y-1 pl-5 text-muted">
                <li>No file is moved, renamed, written or deleted.</li>
                <li>Nothing is searched for or downloaded, and nobody is notified.</li>
                <li>Subtitles are not written next to your files.</li>
              </ul>
            </div>
          </div>
          {scope.kind === 'selected' && (
            <p className="text-muted">
              Files that are not certain yet are only added when you picked them. Any that cannot be added are
              listed afterwards, each with the reason.
            </p>
          )}
          {adopt.isError && <Alert tone="danger">{errorMessage(adopt.error, 'The files could not be added.')}</Alert>}
          <div className="flex justify-end gap-2 pt-1">
            <Button type="button" variant="ghost" onClick={onClose} disabled={adopt.isPending}>
              Cancel
            </Button>
            <Button type="button" loading={adopt.isPending} onClick={() => adopt.mutate(scope)}>
              Add {noun}
            </Button>
          </div>
        </div>
      )}
    </Modal>
  )
}
