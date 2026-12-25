import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { identityApi } from '@/api/endpoints'
import type { AccountSession } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatRelative } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { ErrorState } from '@/ui/ErrorState'
import { Spinner } from '@/ui/Spinner'

/**
 * Where this account is signed in. The label is a short name the server derived (browser and system),
 * because the raw user agent and the address are not kept. Ending a session takes effect on that
 * device's next request; this one is never offered, since signing out is its own button.
 */
export function SessionsSection() {
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<string | null>(null)
  const sessions = useQuery({ queryKey: ['account', 'sessions'], queryFn: identityApi.sessions })
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['account', 'sessions'] })

  const endOne = useMutation({
    mutationFn: (id: string) => identityApi.endSession(id),
    onMutate: () => setMessage(null),
    onSuccess: refresh,
  })
  const endOthers = useMutation({
    mutationFn: identityApi.endOtherSessions,
    onMutate: () => setMessage(null),
    onSuccess: async (result) => {
      setMessage(
        result.ended === 0
          ? 'There was nothing else to sign out.'
          : `Signed out of ${result.ended} other ${result.ended === 1 ? 'session' : 'sessions'}.`,
      )
      await refresh()
    },
  })

  const others = sessions.data?.filter((session) => !session.isCurrent) ?? []
  const failure = endOne.error ?? endOthers.error

  return (
    <Card as="section" className="space-y-3">
      <h2 className="font-medium text-fg">Where you are signed in</h2>
      <p className="text-sm text-muted">
        Sign out a device you do not recognise. It stops working on its next request.
      </p>

      {sessions.isPending ? (
        <div className="grid place-items-center py-6">
          <Spinner className="size-6 text-accent" />
        </div>
      ) : sessions.isError ? (
        <ErrorState message={errorMessage(sessions.error, 'Could not load your sessions.')} onRetry={() => void sessions.refetch()} />
      ) : sessions.data.length === 0 ? (
        <p className="text-sm text-muted">No active sessions.</p>
      ) : (
        <ul className="divide-y divide-line-soft">
          {sessions.data.map((session) => (
            <SessionRow
              key={session.id}
              session={session}
              busy={endOne.isPending && endOne.variables === session.id}
              onEnd={() => endOne.mutate(session.id)}
            />
          ))}
        </ul>
      )}

      {failure && <Alert tone="danger">{errorMessage(failure, 'Could not sign that session out.')}</Alert>}
      {message && <Alert tone="success">{message}</Alert>}

      {others.length > 0 && (
        <Button variant="subtle" loading={endOthers.isPending} onClick={() => endOthers.mutate()}>
          Sign out all other sessions
        </Button>
      )}
    </Card>
  )
}

function SessionRow({ session, busy, onEnd }: { session: AccountSession; busy: boolean; onEnd: () => void }) {
  return (
    <li className="flex flex-wrap items-center justify-between gap-3 py-3">
      <div className="min-w-0">
        <div className="flex flex-wrap items-center gap-2">
          <p className="font-medium text-fg">{session.label}</p>
          {session.isCurrent && <Badge tone="info">This device</Badge>}
        </div>
        <p className="text-xs text-faint">
          Signed in {formatRelative(session.createdAt)} · last active {formatRelative(session.lastActiveAt)}
        </p>
      </div>
      {!session.isCurrent && (
        <Button size="sm" variant="ghost" loading={busy} aria-label={`Sign out ${session.label}`} onClick={onEnd}>
          Sign out
        </Button>
      )}
    </li>
  )
}
