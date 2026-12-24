import { playbackApi } from '@/api/endpoints'
import { ApiError } from '@/lib/api'

/**
 * How long to wait before each attempt to get a dropped stream back, in milliseconds. The list is the
 * bound: after the last one the viewer gets the failure screen and a Retry, so a server that is gone for
 * good is not asked again for ever, and many tabs coming back at once do not all ask in the same second.
 */
export const RECONNECT_DELAYS_MS: readonly number[] = [1_000, 2_000, 4_000, 8_000, 15_000, 30_000]

/**
 * How long a stream that was brought back has to play before the next drop counts as a new one. Without it a
 * stream that starts well and dies again each time would be brought back for ever.
 */
export const STEADY_MS = 60_000

/** Read at each attempt, so a test can shorten the waits without waiting them out. */
export const reconnectPolicy = {
  delaysMs: RECONNECT_DELAYS_MS,
  steadyMs: STEADY_MS,
  random: Math.random,
}

/** The wait before attempt `attempt` (1-based), spread by up to a quarter either way. */
export function reconnectDelay(attempt: number): number {
  const { delaysMs, random } = reconnectPolicy
  const base = delaysMs[Math.min(Math.max(attempt, 1), delaysMs.length) - 1] ?? 0
  return Math.round(base * (0.75 + random() * 0.5))
}

/** How many attempts a drop gets before the failure screen. */
export function maxReconnectAttempts(): number {
  return reconnectPolicy.delaysMs.length
}

/** Why the server ended a conversion, when starting it again would only end the same way. */
const BEYOND_THE_SERVER: ReadonlySet<string> = new Set(['playback.too_slow', 'playback.out_of_memory'])

/** How long a server that does not answer may hold up the next attempt. */
const ASK_TIMEOUT_MS = 3_000

/**
 * Whether the server ended this session because converting it is more than the machine can do. Unknown is no: a
 * server that is away, or that has no reason to give, is what reopening is for.
 */
export async function isBeyondTheServer(sessionId: string | null): Promise<boolean> {
  if (!sessionId) return false
  const code = await playbackApi
    .session(sessionId, AbortSignal.timeout(ASK_TIMEOUT_MS))
    .then((detail) => detail.session.failure?.code)
    .catch(() => undefined)
  return code !== undefined && BEYOND_THE_SERVER.has(code)
}

/**
 * Whether a failed attempt to open a session is worth another go: the network or the server is not
 * answering (a restart, a proxy's error page), as opposed to an answer that will not change by waiting —
 * the file is missing, the title is hidden, the viewer's session is over.
 */
export function isTransientFailure(error: unknown): boolean {
  if (!(error instanceof ApiError)) return true
  return error.status >= 500 || error.status === 408 || error.status === 0
}
