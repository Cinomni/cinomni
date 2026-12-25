import { randomBytes } from 'node:crypto'
import { Api } from './support/api'
import { keepOutOfTheLog, restartHost } from './support/env'

// Credentials exist for one run only: random, never written to a file, and handed to the workers
// through the environment. The installation under test starts without an administrator, so these are
// the ones the first journey creates and every other journey signs in with.
export default async function globalSetup(): Promise<void> {
  const port = process.env.CINOMNI_E2E_PORT ?? '5290'
  const baseURL = process.env.CINOMNI_E2E_URL ?? `http://127.0.0.1:${port}`

  const response = await fetch(`${baseURL}/health`).catch(() => null)
  if (!response || !response.ok) {
    throw new Error(
      `The test host does not answer at ${baseURL}. Start it first: bash tests/e2e/scripts/e2e-up.sh`,
    )
  }

  const secret = () => randomBytes(18).toString('base64url')
  process.env.E2E_ADMIN_USER = 'admin-' + randomBytes(3).toString('hex')
  process.env.E2E_ADMIN_PASSWORD = keepOutOfTheLog(secret())

  // The credentials above belong to this run. An installation that already has an administrator was
  // left by an earlier run and does not know them, so it is started again from an empty database.
  const needsSetup = ((await (await fetch(`${baseURL}/api/identity/setup-required`)).json()) as { setupRequired: boolean })
    .setupRequired
  if (!needsSetup) restartHost({ reset: true })
  await Api.admin()
}
