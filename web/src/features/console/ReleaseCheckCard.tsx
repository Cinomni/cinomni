import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { administrationApi } from '@/api/endpoints'
import type { ReleaseCheckFailure, ReleaseCheckStatus, ReleaseCheckState } from '@/api/types'
import { errorMessage } from '@/lib/api'
import { formatDateTime, formatRelative } from '@/lib/format'
import { Alert } from '@/ui/Alert'
import { Badge, type Tone } from '@/ui/Badge'
import { Button } from '@/ui/Button'
import { Card } from '@/ui/Card'
import { ErrorState } from '@/ui/ErrorState'
import { LoadingBlock } from '@/ui/LoadingBlock'

const releaseCheckQueryKey = ['operations', 'updates'] as const

const CHANNEL_SETTING = '/console/settings#settings-updates'

/** The only pages this card links to outside the installation. */
const RELEASE_PAGES = 'https://github.com/Cinomni/cinomni/releases/tag/'

const BADGE: Record<ReleaseCheckState, { tone: Tone; label: string }> = {
  Off: { tone: 'neutral', label: 'Off' },
  NotChecked: { tone: 'neutral', label: 'Not checked yet' },
  NothingInChannel: { tone: 'neutral', label: 'Nothing in this channel' },
  UpToDate: { tone: 'success', label: 'Up to date' },
  UpdateAvailable: { tone: 'info', label: 'New release' },
  InstalledIsNewer: { tone: 'neutral', label: 'Ahead of this channel' },
  InstalledIsUnknown: { tone: 'neutral', label: 'Cannot compare' },
  AnswerIsOld: { tone: 'neutral', label: 'Not checked lately' },
}

const CHANNEL_TEXT: Record<ReleaseCheckStatus['channel'], string> = {
  Off: 'Off',
  Stable: 'Stable: finished releases only',
  Beta: 'Beta: stable, beta and rc',
  Alpha: 'Alpha: every release',
}

/** What the comparison means. The server made it; these are only its words. */
const STATE_TEXT: Record<Exclude<ReleaseCheckState, 'Off'>, string> = {
  NotChecked: 'No check has succeeded yet. It is tried again by itself, or press Check now.',
  NothingInChannel: 'No release has been published in this channel yet.',
  UpToDate: 'This installation runs the newest release of its channel.',
  UpdateAvailable: 'There is a newer release than the one that runs here. Nothing is installed until you do it.',
  InstalledIsNewer:
    'What runs here is newer than anything in this channel: a build from source, or a prerelease while the channel offers only calmer ones. There is nothing to do.',
  InstalledIsUnknown: 'This build does not say which version it is, so it cannot be compared with the newest release.',
  AnswerIsOld:
    'The last check that worked was too long ago to say whether there is a newer release. It is tried again by itself, or press Check now.',
}

const FIRST_CHECK = 'Nobody has been asked yet. The first check runs by itself within a quarter of an hour, or press Check now.'

/** Started and not heard of again: running right now, or cut short. Not a failure to report as one. */
const UNFINISHED = 'unfinished'

function failureText({ reason, status }: ReleaseCheckFailure): string {
  switch (reason) {
    case UNFINISHED:
      return 'It may still be running. If it was cut short, it is made again by itself.'
    case 'unreachable':
      return 'GitHub could not be reached. Cinomni works without it; only this check needs the connection.'
    case 'timeout':
      return 'GitHub did not answer in time.'
    case 'rate_limited':
      return 'GitHub asked this address to wait before asking again. The next check respects that.'
    case 'redirected':
      return 'GitHub answered with a redirect, which is never followed.'
    case 'http_status':
      return `GitHub answered with an error${status === null ? '' : ` (HTTP ${status})`}.`
    case 'too_large':
      return 'The answer was larger than a list of releases can be, so it was dropped.'
    case 'unreadable':
      return 'The answer was not a list of releases. A network that asks you to sign in can cause this.'
    default:
      return 'The last check did not work.'
  }
}

function UpgradeSteps({ version, notesUrl }: { version: string; notesUrl: string }) {
  return (
    <div>
      <h3 className="text-sm font-medium text-fg">Upgrading to {version}</h3>
      <ol className="mt-1 list-decimal space-y-1.5 pl-5 text-sm text-muted">
        <li>
          Read the release notes of every version between yours and this one.
          {notesUrl.startsWith(RELEASE_PAGES) && (
            <>
              {' '}
              <a className="text-accent underline-offset-4 hover:underline" href={notesUrl} rel="noreferrer">
                Release notes of {version}
              </a>
            </>
          )}
        </li>
        <li>
          Take a backup first: <span className="text-fg">Back up now</span>, then{' '}
          <span className="text-fg">Check this set</span>, and copy it off this machine. It is the only way back.
        </li>
        <li>
          Set <span className="break-all font-mono">CINOMNI_IMAGE_TAG={version}</span> in{' '}
          <span className="font-mono">.env</span>.
        </li>
        <li>
          Run <span className="font-mono">docker compose pull</span>, then{' '}
          <span className="font-mono">docker compose up -d</span>.
        </li>
      </ol>
      <p className="mt-2 text-xs text-faint">
        The full steps and the way back are in <span className="font-mono">docs/administration/upgrading.md</span>.
        Cinomni never downloads or installs a version by itself.
      </p>
    </div>
  )
}

function Body({ status }: { status: ReleaseCheckStatus }) {
  const queryClient = useQueryClient()
  const check = useMutation({
    mutationFn: administrationApi.checkForReleases,
    onSettled: () => queryClient.invalidateQueries({ queryKey: releaseCheckQueryKey }),
  })

  if (status.state === 'Off') {
    return (
      <>
        <p className="text-sm text-muted">
          This installation runs <span className="break-all font-mono text-fg">{status.installed}</span> and asks nobody
          whether there is a newer one. Turned on, it asks GitHub once a day which releases of Cinomni exist, sends
          nothing about this installation, and only tells you: it never installs anything.
        </p>
        <p className="text-sm">
          <Link to={CHANNEL_SETTING} className="text-accent underline-offset-4 hover:underline">
            Choose a channel in Settings
          </Link>
        </p>
      </>
    )
  }

  const { newest, failure } = status

  return (
    <>
      <p className="text-sm text-muted">
        {status.state === 'NotChecked' && !status.lastAttemptAt ? FIRST_CHECK : STATE_TEXT[status.state]}
      </p>

      {failure && (
        <Alert
          tone="warning"
          title={failure.reason === UNFINISHED ? 'The last check has not finished' : 'The last check did not work'}
        >
          {failureText(failure)}
          {status.lastAttemptAt && <span className="text-faint"> (tried {formatRelative(status.lastAttemptAt)})</span>}
          {status.lastSuccessAt && ' What is shown here is from the last check that worked.'}
        </Alert>
      )}
      {check.isError && <Alert tone="info">{errorMessage(check.error, 'The check could not be started.')}</Alert>}

      <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-2">
        <div>
          <dt className="text-faint">Installed</dt>
          <dd className="break-all font-mono text-fg">{status.installed}</dd>
        </div>
        <div>
          <dt className="text-faint">Newest in the channel</dt>
          <dd className="text-fg">
            {newest ? (
              <>
                <span className="break-all font-mono">{newest.version}</span>, {formatDateTime(newest.publishedAt)}
              </>
            ) : (
              'None known'
            )}
          </dd>
        </div>
        <div>
          <dt className="text-faint">Channel</dt>
          <dd className="text-fg">
            {CHANNEL_TEXT[status.channel]} (change in{' '}
            <Link to={CHANNEL_SETTING} className="text-accent underline-offset-4 hover:underline">
              Settings
            </Link>
            )
          </dd>
        </div>
        <div>
          <dt className="text-faint">Last successful check</dt>
          <dd className="text-fg">{status.lastSuccessAt ? formatRelative(status.lastSuccessAt) : 'None yet'}</dd>
        </div>
      </dl>

      <Button loading={check.isPending} disabled={check.isPending} onClick={() => check.mutate()}>
        Check now
      </Button>

      {status.state === 'UpdateAvailable' && newest && (
        <UpgradeSteps version={newest.version} notesUrl={newest.notesUrl} />
      )}
    </>
  )
}

/**
 * New releases: whether the installation looks for them, what it runs, the newest its channel offers,
 * and how to get there by hand. The server compares the versions and keeps the last answer, so this
 * says the same without a connection.
 */
export function ReleaseCheckCard() {
  const releases = useQuery({
    queryKey: releaseCheckQueryKey,
    queryFn: administrationApi.releases,
    // The channel is changed on another page; coming back from it must not show the old one.
    staleTime: 0,
    refetchInterval: 60_000,
  })

  return (
    <Card as="section" className="space-y-3" aria-labelledby="releases-heading">
      <div className="flex items-center justify-between gap-3">
        <h2 id="releases-heading" className="font-medium text-fg">
          New releases
        </h2>
        {releases.data && <Badge tone={BADGE[releases.data.state].tone}>{BADGE[releases.data.state].label}</Badge>}
      </div>

      {releases.isPending ? (
        <LoadingBlock size="sm" label="Reading what is known about releases" />
      ) : releases.isError ? (
        <ErrorState
          title="What is known about releases could not be read"
          message={errorMessage(releases.error)}
          onRetry={() => void releases.refetch()}
        />
      ) : (
        <Body status={releases.data} />
      )}
    </Card>
  )
}
