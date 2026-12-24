import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryRoot } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { Switch } from '@/ui/Switch'
import { FilesTable } from './FilesTable'
import { useInvalidateFolders } from './folderQueries'
import { RemoveFolderDialog } from './RemoveFolderDialog'
import { ScanPanel } from './ScanPanel'

/** One folder: what it is, the two switches that govern it, its scan, and its files. */
export function FolderPanel({ root, onRemoved }: { root: LibraryRoot; onRemoved: () => void }) {
  const invalidate = useInvalidateFolders()
  const [removing, setRemoving] = useState(false)

  const update = useMutation({
    mutationFn: (body: { enabled?: boolean; autoAdopt?: boolean }) => libraryFoldersApi.updateRoot(root.id, body),
    onSuccess: () => invalidate(),
  })

  return (
    <div className="space-y-6">
      <Card as="section" className="space-y-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="min-w-0">
            <h2 className="flex flex-wrap items-center gap-2 font-medium text-fg">
              {root.name}
              {root.kind === 'Managed' ? <Badge tone="accent">Cinomni's own library</Badge> : <Badge>Read-only</Badge>}
              {!root.enabled && <Badge tone="warning">Paused</Badge>}
              {root.removing && <Badge tone="warning">Being removed</Badge>}
            </h2>
            <p className="mt-1 break-all font-mono text-xs text-muted">{root.path}</p>
          </div>
          {root.kind === 'Adopted' && (
            <Button size="sm" variant="danger" disabled={root.removing} onClick={() => setRemoving(true)}>
              Remove folder
            </Button>
          )}
        </div>

        {root.kind === 'Adopted' && (
          <p className="text-sm text-muted">
            Cinomni only reads this folder. It never moves, renames, writes or deletes anything in it.
          </p>
        )}

        <div className="grid gap-3 sm:grid-cols-2">
          <label className="flex items-start gap-3 text-sm">
            <Switch
              label="Add new files automatically"
              checked={root.autoAdopt}
              disabled={update.isPending || root.removing}
              onChange={(autoAdopt) => update.mutate({ autoAdopt })}
            />
            <span>
              <span className="block text-fg">Add new files automatically</span>
              <span className="block text-xs text-muted">
                Later scans add the files they are sure about. Doubtful ones always wait for you.
              </span>
            </span>
          </label>
          <label className="flex items-start gap-3 text-sm">
            <Switch
              label="Scan this folder"
              checked={root.enabled}
              disabled={update.isPending || root.removing}
              onChange={(enabled) => update.mutate({ enabled })}
            />
            <span>
              <span className="block text-fg">Scan this folder</span>
              <span className="block text-xs text-muted">
                Off pauses scanning, including the periodic one. Files already added keep playing.
              </span>
            </span>
          </label>
        </div>

        {update.isError && <Alert tone="danger">{errorMessage(update.error)}</Alert>}
      </Card>

      {root.removing ? (
        <Alert tone="info">
          This folder is being removed. Its files leave the library in the background and nothing is deleted from
          the disk.
        </Alert>
      ) : (
        <>
          <Card as="section">
            <ScanPanel root={root} />
          </Card>
          <FilesTable root={root} />
        </>
      )}

      <RemoveFolderDialog root={removing ? root : null} onClose={() => setRemoving(false)} onRemoved={onRemoved} />
    </div>
  )
}
