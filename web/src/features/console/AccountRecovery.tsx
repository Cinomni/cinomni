import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { identityApi } from '@/api/endpoints'
import type { UserAccount } from '@/api/types'
import { ApiError, errorMessage } from '@/lib/api'
import { Alert } from '@/ui/Alert'
import { Button } from '@/ui/Button'
import { Modal } from '@/ui/Modal'

type Step = 'password' | 'two-factor' | 'sign-out' | null

/**
 * What an administrator can do for somebody locked out of their own account. Every action ends all of
 * the account's sessions; the first two also make the member choose a password of their own at next
 * sign-in. Never offered on your own account: the account page has the normal way to do that.
 */
export function AccountRecovery({ user, disabled }: { user: UserAccount; disabled: boolean }) {
  const queryClient = useQueryClient()
  const [step, setStep] = useState<Step>(null)
  const [done, setDone] = useState<string | null>(null)
  const [temporary, setTemporary] = useState<string | null>(null)

  const close = () => {
    setStep(null)
    reset.reset()
    resetTwoFactor.reset()
    signOut.reset()
  }
  const finished = (message: string) => {
    setDone(message)
    setStep(null)
    void queryClient.invalidateQueries({ queryKey: ['audit'] })
  }

  const reset = useMutation({
    mutationFn: () => identityApi.resetUserPassword(user.id),
    onSuccess: (result) => {
      setTemporary(result.temporaryPassword)
      finished(
        `${user.username} was signed out everywhere and has a temporary password. If you did not note it, use Reset password again.`,
      )
    },
  })
  const resetTwoFactor = useMutation({
    mutationFn: () => identityApi.resetUserTwoFactor(user.id),
    onSuccess: () =>
      finished(`Two-step sign-in was turned off for ${user.username}, who was signed out everywhere.`),
  })
  const signOut = useMutation({
    mutationFn: () => identityApi.signUserOutEverywhere(user.id),
    onSuccess: () => finished(`${user.username} was signed out everywhere.`),
  })

  const active = step === 'password' ? reset : step === 'two-factor' ? resetTwoFactor : signOut
  const failure =
    active.error instanceof ApiError && active.error.code === 'identity.two_factor_not_enrolled'
      ? `${user.username} does not use two-step sign-in.`
      : active.isError
        ? errorMessage(active.error, 'That did not go through.')
        : null

  return (
    <div className="mt-3 flex flex-wrap items-center gap-2 border-t border-line pt-3">
      <span className="text-xs font-medium text-faint">Recovery</span>
      <Button size="sm" variant="subtle" disabled={disabled} onClick={() => setStep('password')}>
        Reset password
      </Button>
      <Button
        size="sm"
        variant="subtle"
        disabled={disabled || !user.twoFactorEnabled}
        title={user.twoFactorEnabled ? undefined : `${user.username} does not use two-step sign-in.`}
        onClick={() => setStep('two-factor')}
      >
        Reset two-step sign-in
      </Button>
      <Button size="sm" variant="subtle" disabled={disabled} onClick={() => setStep('sign-out')}>
        Sign out everywhere
      </Button>

      {!user.twoFactorEnabled && (
        <span className="basis-full text-xs text-faint">{user.username} does not use two-step sign-in.</span>
      )}

      {done && (
        <Alert tone="success" className="basis-full">
          {done}
        </Alert>
      )}

      <Modal open={step !== null} onClose={close} title={titleFor(step, user)}>
        <div className="flex flex-col gap-4">
          <p className="text-sm text-muted">{bodyFor(step, user)}</p>
          {failure && <Alert tone="danger">{failure}</Alert>}
          <div className="mt-1 flex justify-end gap-2">
            <Button type="button" variant="ghost" onClick={close}>
              Cancel
            </Button>
            <Button
              variant="danger"
              loading={active.isPending}
              onClick={() => {
                setDone(null)
                active.mutate()
              }}
            >
              {step === 'password' ? 'Reset password' : step === 'two-factor' ? 'Reset two-step sign-in' : 'Sign out everywhere'}
            </Button>
          </div>
        </div>
      </Modal>

      <Modal open={temporary !== null} dismissible={false} onClose={() => setTemporary(null)} title={`Temporary password for ${user.username}`}>
        <div className="flex flex-col gap-4">
          <p className="text-sm text-muted">
            Give it to {user.username} in person or over a channel you trust. It is shown only now. They are signed
            out everywhere and must choose a password of their own the first time they sign in.
          </p>
          <p
            className="select-all break-all rounded-control bg-elevated px-3 py-2 font-mono text-body text-fg"
            data-testid="temporary-password"
          >
            {temporary}
          </p>
          <div className="flex justify-end gap-2">
            <CopyButton value={temporary ?? ''} />
            <Button onClick={() => setTemporary(null)}>Done</Button>
          </div>
        </div>
      </Modal>
    </div>
  )
}

function CopyButton({ value }: { value: string }) {
  const [copied, setCopied] = useState<'yes' | 'no' | null>(null)
  return (
    <Button
      variant="subtle"
      onClick={() => {
        // Clipboard access needs a secure origin; on plain http the text above is selected with one click.
        if (!navigator.clipboard) {
          setCopied('no')
          return
        }
        navigator.clipboard.writeText(value).then(
          () => setCopied('yes'),
          () => setCopied('no'),
        )
      }}
    >
      {copied === 'yes' ? 'Copied' : copied === 'no' ? 'Select it above to copy' : 'Copy'}
    </Button>
  )
}

function titleFor(step: Step, user: UserAccount): string {
  if (step === 'password') return `Reset the password of ${user.username}?`
  if (step === 'two-factor') return `Reset two-step sign-in for ${user.username}?`
  return `Sign ${user.username} out everywhere?`
}

function bodyFor(step: Step, user: UserAccount): string {
  const admin = user.isAdministrator ? ' This is an administrator account: they lose access to this console until they sign in again.' : ''
  if (step === 'password') {
    return `A temporary password replaces theirs and every device is signed out. They must choose a new password at the next sign-in. The activity log records who did it.${admin}`
  }
  if (step === 'two-factor') {
    return `Their authenticator and recovery codes stop working and every device is signed out. They keep their password but must choose a new one at the next sign-in, and can set up two-step sign-in again from Your account.${admin}`
  }
  return `Every device signed in as ${user.username} stops working and anything playing ends. Their password stays as it is.${admin}`
}
