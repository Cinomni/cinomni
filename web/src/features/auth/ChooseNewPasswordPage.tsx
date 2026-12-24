import { useState, type FormEvent } from 'react'
import { useMutation } from '@tanstack/react-query'
import { identityApi } from '@/api/endpoints'
import type { RecoveryNotice } from '@/api/types'
import { useAuth } from '@/auth/useAuth'
import { SourceOffer } from '@/components/SourceOffer'
import { ApiError, errorMessage } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { ApertureMark } from '@/ui/Brand'
import { Button } from '@/ui/Button'
import { TextField } from '@/ui/TextField'

const MINIMUM_LENGTH = 8

/** What an administrator did, in the words the member needs on the way back in. */
function noticeText(notice: RecoveryNotice | null): string {
  if (notice?.kind === 'TwoFactorReset') {
    return `An administrator turned off two-step sign-in on your account on ${formatDateTime(notice.at)}. You can set it up again from Your account once you are in.`
  }
  if (notice?.kind === 'BothReset') {
    return `An administrator set a temporary password on your account and turned off two-step sign-in, starting on ${formatDateTime(notice.at)}. You can set up two-step sign-in again from Your account once you are in.`
  }
  if (notice?.kind === 'PasswordReset') {
    return `An administrator set a temporary password on your account on ${formatDateTime(notice.at)}.`
  }
  return 'An administrator changed how you sign in.'
}

/**
 * The only screen a signed-in account sees while an administrator's recovery is unanswered: the server
 * refuses everything else until a password of the member's own is chosen, so offering anything else
 * would be offering buttons that fail. The current password asked for is the one they just signed in
 * with, which the server needs for the same reason the normal change does.
 */
export function ChooseNewPasswordPage() {
  const { user, refreshUser, logout } = useAuth()
  const [current, setCurrent] = useState('')
  const [next, setNext] = useState('')
  const [confirmation, setConfirmation] = useState('')
  const [mismatch, setMismatch] = useState(false)

  const change = useMutation({
    mutationFn: () => identityApi.changePassword(current, next),
    // The account stops reporting the requirement; the app behind this screen opens by itself.
    onSuccess: () => refreshUser(),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    if (next !== confirmation) {
      setMismatch(true)
      return
    }
    setMismatch(false)
    change.mutate()
  }

  const failure =
    change.error instanceof ApiError && change.error.status === 401
      ? 'The password you signed in with is not correct.'
      : errorMessage(change.error, 'Your password could not be changed.')

  return (
    <div className="grid min-h-dvh place-items-center bg-bg px-4 py-8">
      <div className="w-full max-w-sm">
        <div className="mb-6 flex flex-col items-center gap-3 text-center">
          <ApertureMark className="size-12 text-accent" />
          <div>
            <h1 className="text-title font-bold tracking-brand">Choose a new password</h1>
            <p className="mt-1 text-meta text-muted">
              Signed in as {user?.username ?? 'your account'}. Pick a password only you know before you continue.
            </p>
          </div>
        </div>

        <Alert tone="info" className="mb-4">
          {noticeText(user?.recoveryNotice ?? null)}
        </Alert>

        <form onSubmit={submit} className="flex flex-col gap-4 rounded-panel bg-surface p-6 ring-1 ring-line-soft">
          <TextField
            label="Password you signed in with"
            type="password"
            autoComplete="current-password"
            autoFocus
            required
            value={current}
            onChange={(event) => setCurrent(event.target.value)}
          />
          <TextField
            label="New password"
            type="password"
            autoComplete="new-password"
            required
            minLength={MINIMUM_LENGTH}
            hint={`At least ${MINIMUM_LENGTH} characters.`}
            value={next}
            onChange={(event) => setNext(event.target.value)}
          />
          <TextField
            label="Confirm new password"
            type="password"
            autoComplete="new-password"
            required
            value={confirmation}
            onChange={(event) => setConfirmation(event.target.value)}
          />

          {mismatch && <Alert tone="danger">The new password and its confirmation do not match.</Alert>}
          {change.isError && <Alert tone="danger">{failure}</Alert>}

          <Button type="submit" loading={change.isPending} className="w-full">
            Save and continue
          </Button>
          <Button type="button" variant="ghost" className="w-full" onClick={() => void logout()}>
            Sign out
          </Button>
        </form>
        <p className="mt-6 text-center text-xs text-faint">
          <SourceOffer />
        </p>
      </div>
    </div>
  )
}
