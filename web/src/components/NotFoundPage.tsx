import { useLocation } from 'react-router'
import { useAuth } from '@/auth/useAuth'
import { ButtonLink } from '@/ui/Button'
import { PageHeader } from './PageHeader'

/** Enough of an address to recognise it; a pasted one can be any length. */
const SHOWN_ADDRESS_LENGTH = 200

function Explanation() {
  const { pathname } = useLocation()
  const shown = pathname.length > SHOWN_ADDRESS_LENGTH ? `${pathname.slice(0, SHOWN_ADDRESS_LENGTH)}…` : pathname

  return (
    <div className="space-y-1.5 text-sm text-muted">
      <p>
        There is nothing at <span className="break-all font-mono text-fg">{shown}</span>
      </p>
      <p>The address may be mistyped, or the page may have moved since the link was made.</p>
    </div>
  )
}

/**
 * An address no page answers to. It says so and offers ways on, instead of taking the viewer to Home as if
 * that were what they had asked for. The administration link is offered only to who can use it.
 */
export function NotFoundPage() {
  const { user } = useAuth()

  return (
    <>
      <PageHeader title="Page not found" />
      <div className="space-y-6">
        <Explanation />
        <div className="flex flex-wrap gap-3">
          <ButtonLink to="/">Go to Home</ButtonLink>
          <ButtonLink to="/movies" variant="subtle">
            Movies
          </ButtonLink>
          <ButtonLink to="/series" variant="subtle">
            Series
          </ButtonLink>
          {user?.isAdministrator && (
            <ButtonLink to="/console" variant="subtle">
              Administration
            </ButtonLink>
          )}
        </div>
      </div>
    </>
  )
}

/** The same inside the console, which keeps its sections beside it. Only an administrator gets this far. */
export function ConsoleNotFoundPage() {
  return (
    <div className="space-y-6">
      <h2 className="text-section text-fg">Page not found</h2>
      <Explanation />
      <ButtonLink to="/console">Go to System</ButtonLink>
    </div>
  )
}
