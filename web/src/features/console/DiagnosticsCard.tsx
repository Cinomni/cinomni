import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { administrationApi } from '@/api/endpoints'
import { errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { LoadingBlock } from '@/ui/LoadingBlock'
import { Modal } from '@/ui/Modal'

/** What the report holds, in the words an operator needs to decide whether to send it. */
const CONTAINS = [
  'Version, uptime and the readiness check results.',
  'Free and used bytes of each storage area, by name.',
  'Backup status: counts, ages and the last failure code.',
  'Queue depth, failed commands by type with error codes, and when each job last ran.',
  'Which settings are set and where they come from (never their values).',
  'Hardware acceleration flags, the egress mode and counts of accounts, indexers and library files.',
]

const NEVER = [
  'Passwords, keys, tokens or any setting value.',
  'Folder paths, host names or addresses.',
  'User names, e-mail addresses, indexer URLs or media titles.',
]

function download(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: 'application/json' }))
  const link = document.createElement('a')
  link.href = url
  link.download = name
  document.body.appendChild(link)
  link.click()
  link.remove()
  URL.revokeObjectURL(url)
}

function ExportModal({ open, onClose }: { open: boolean; onClose: () => void }) {
  const report = useQuery({
    queryKey: ['operations', 'diagnostics'],
    queryFn: administrationApi.diagnostics,
    enabled: open,
    // Each opening is a fresh snapshot of the installation, not a cached one.
    staleTime: 0,
    gcTime: 0,
  })
  const text = report.data ? JSON.stringify(report.data, null, 2) : ''

  return (
    <Modal open={open} onClose={onClose} title="Diagnostic export">
      <div className="space-y-4">
        <div className="grid gap-4 text-sm sm:grid-cols-2">
          <div>
            <p className="font-medium text-fg">What is in it</p>
            <ul className="mt-1 list-disc space-y-1 pl-5 text-muted">
              {CONTAINS.map((line) => (
                <li key={line}>{line}</li>
              ))}
            </ul>
          </div>
          <div>
            <p className="font-medium text-fg">What is never in it</p>
            <ul className="mt-1 list-disc space-y-1 pl-5 text-muted">
              {NEVER.map((line) => (
                <li key={line}>{line}</li>
              ))}
            </ul>
          </div>
        </div>

        {report.isPending ? (
          <LoadingBlock size="sm" label="Building the report" />
        ) : report.isError ? (
          <Alert tone="danger">{errorMessage(report.error, 'The report could not be built.')}</Alert>
        ) : (
          <>
            <p className="text-sm text-muted">This is the whole file, exactly as it will be saved. Read it before you send it.</p>
            <pre
              tabIndex={0}
              aria-label="Diagnostic report"
              className="max-h-72 overflow-auto rounded-control bg-elevated p-3 text-xs text-fg"
            >
              {text}
            </pre>
          </>
        )}

        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose}>
            Close
          </Button>
          <Button
            disabled={!report.data}
            onClick={() => {
              const stamp = new Date().toISOString().slice(0, 10)
              download(`cinomni-diagnostics-${stamp}.json`, text)
            }}
          >
            Download
          </Button>
        </div>
      </div>
    </Modal>
  )
}

/** The redacted report an operator attaches to a request for help. It is shown in full before it is saved. */
export function DiagnosticsCard() {
  const [open, setOpen] = useState(false)
  return (
    <Card as="section" className="space-y-3" aria-labelledby="diagnostics-heading">
      <h2 id="diagnostics-heading" className="font-medium text-fg">
        Diagnostics
      </h2>
      <p className="text-sm text-muted">
        When something is wrong and you ask for help, attach a diagnostic export. It is built from a fixed list of
        facts and holds no secret, path, name or title. You see all of it before it is saved.
      </p>
      <Button size="sm" variant="subtle" onClick={() => setOpen(true)}>
        Export diagnostics…
      </Button>
      <ExportModal open={open} onClose={() => setOpen(false)} />
    </Card>
  )
}
