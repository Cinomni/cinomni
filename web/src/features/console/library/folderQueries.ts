import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { libraryFoldersApi } from '@/api/endpoints'
import type { LibraryRoot } from '@/api/types'
import { isActiveScan } from './folderLabels'

export const FOLDER_KEYS = {
  all: ['library-folders'] as const,
  roots: ['library-folders', 'roots'] as const,
  files: ['library-folders', 'files'] as const,
  scans: (rootId: string) => ['library-folders', 'scans', rootId] as const,
  skipped: (scanId: string) => ['library-folders', 'skipped', scanId] as const,
}

/** Whether anything about a folder is still moving, which is what makes the page ask again. */
export function isBusy(root: LibraryRoot): boolean {
  return isActiveScan(root.lastScan) || root.removing || root.counts.adopting > 0
}

/** The folders, asked again every couple of seconds while a scan, an adoption or a removal is under way. */
export function useLibraryRoots() {
  return useQuery({
    queryKey: FOLDER_KEYS.roots,
    queryFn: () => libraryFoldersApi.roots(),
    refetchInterval: (query) => (query.state.data?.some(isBusy) ? 2_000 : false),
  })
}

/** Everything a change to a file or a scan can make stale: counts, the table and the history. */
export function useInvalidateFolders() {
  const queryClient = useQueryClient()
  return () => queryClient.invalidateQueries({ queryKey: FOLDER_KEYS.all })
}

export function useConfirmLibrary() {
  const invalidate = useInvalidateFolders()
  return useMutation({
    mutationFn: () => libraryFoldersApi.confirmLibrary(),
    onSettled: () => invalidate(),
  })
}

export function useStartScan() {
  const invalidate = useInvalidateFolders()
  return useMutation({
    mutationFn: (rootId: string) => libraryFoldersApi.startScan(rootId),
    onSuccess: () => invalidate(),
  })
}
