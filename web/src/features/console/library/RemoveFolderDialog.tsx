import { useMutation } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryRoot } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Modal } from '@/ui/Modal'
import { useInvalidateFolders } from './folderQueries'

/**
 * Forgetting a folder is the only way to remove one, and it is said plainly: the files are not touched.
 * What is lost is the folder's place in the library, not anything on the disk.
 */
export function RemoveFolderDialog({
  root,
  onClose,
  onRemoved,
}: {
  root: LibraryRoot | null
  onClose: () => void
  onRemoved: () => void
}) {
  const invalidate = useInvalidateFolders()
  const remove = useMutation({
    mutationFn: (id: string) => libraryFoldersApi.removeRoot(id),
    onSuccess: () => {
      void invalidate()
      onRemoved()
      onClose()
    },
  })

  return (
    <Modal open={root !== null} onClose={onClose} title="Remove this folder?">
      {root && (
        <div className="space-y-3 text-sm">
          <p className="text-fg">
            Cinomni stops using <span className="font-medium">{root.name}</span> and forgets the{' '}
            {root.counts.registered} file{root.counts.registered === 1 ? '' : 's'} it added to the library.
          </p>
          <ul className="list-disc space-y-1 pl-5 text-muted">
            <li>No file or folder is deleted, moved or changed on the disk.</li>
            <li>Titles that only had files from this folder show as unavailable until they get one again.</li>
            <li>Watch progress is kept.</li>
          </ul>
          {remove.isError && <Alert tone="danger">{errorMessage(remove.error, 'The folder could not be removed.')}</Alert>}
          <div className="flex justify-end gap-2 pt-1">
            <Button type="button" variant="ghost" onClick={onClose} disabled={remove.isPending}>
              Keep it
            </Button>
            <Button type="button" variant="danger" loading={remove.isPending} onClick={() => remove.mutate(root.id)}>
              Remove folder
            </Button>
          </div>
        </div>
      )}
    </Modal>
  )
}
