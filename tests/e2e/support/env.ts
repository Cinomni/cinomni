import { execFileSync } from 'node:child_process'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))

export const port = process.env.CINOMNI_E2E_PORT ?? '5290'
export const baseURL = process.env.CINOMNI_E2E_URL ?? `http://127.0.0.1:${port}`
/** The directory e2e-up.sh keeps the library, staging and fixtures in. */
export const e2eDir = process.env.CINOMNI_E2E_DIR ?? join(process.env.RUNNER_TEMP ?? process.env.TMPDIR ?? '/tmp', 'cinomni-e2e')
export const database = process.env.CINOMNI_E2E_DATABASE ?? 'cinomni_e2e'

export const admin = {
  get username(): string {
    return required('E2E_ADMIN_USER')
  },
  get password(): string {
    return required('E2E_ADMIN_PASSWORD')
  },
}

function required(name: string): string {
  const value = process.env[name]
  if (!value) throw new Error(`${name} is not set; global-setup.ts creates it for each run.`)
  return value
}

/**
 * Has GitHub show `***` in place of this for the rest of the job. A step that fails prints what it typed and what it
 * found, and that log can be read by anybody. Everywhere else it does nothing.
 */
export function keepOutOfTheLog(secret: string): string {
  if (process.env.GITHUB_ACTIONS) process.stdout.write(`::add-mask::${secret}\n`)
  return secret
}

/** A secret for a test account: random, and long enough to pass the product's own rules. */
export function newSecret(): string {
  return keepOutOfTheLog('pw-' + Math.random().toString(36).slice(2, 12) + Math.random().toString(36).slice(2, 12))
}

/**
 * Stops the test host and starts it again, on the same database (the default) or on an empty one.
 * This is the "reboot" of the journeys that say "survives a restart": it is the real process that goes
 * away, not a page reload. It is asked to stop, unless `kill` says that it goes without a word.
 */
export function restartHost(options: { reset: boolean; kill?: boolean }): void {
  const scripts = join(here, '..', 'scripts')
  const env = { ...process.env, CINOMNI_E2E_RESET: options.reset ? '1' : '0' }
  execFileSync('bash', [join(scripts, 'e2e-down.sh')], { env: { ...env, CINOMNI_E2E_KILL: options.kill ? '1' : '0' }, stdio: 'inherit' })
  execFileSync('bash', [join(scripts, 'e2e-up.sh')], { env, stdio: 'inherit' })
}

/** Rows of a query against the installation's own database, as arrays of text (psql, unaligned). */
export function sql(query: string): string[][] {
  const output = execFileSync(
    'psql',
    [
      '-h', process.env.CINOMNI_DB_HOST ?? '127.0.0.1',
      '-p', process.env.CINOMNI_DB_PORT ?? '5442',
      '-U', process.env.CINOMNI_DB_USER ?? 'cinomni',
      '-d', database,
      '-X', '-A', '-t', '-F', '\t', '-v', 'ON_ERROR_STOP=1', '-c', query,
    ],
    { env: { ...process.env, PGPASSWORD: process.env.CINOMNI_DB_PASSWORD ?? 'cinomni_dev' }, encoding: 'utf8' },
  )
  return output
    .split('\n')
    .filter((line) => line.length > 0)
    .map((line) => line.split('\t'))
}

/** The one value of a one-row, one-column query. */
export function scalar(query: string): string {
  const rows = sql(query)
  const value = rows[0]?.[0]
  if (value === undefined) throw new Error(`The query returned no row: ${query}`)
  return value
}
