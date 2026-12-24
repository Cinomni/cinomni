import { expect } from '@playwright/test'
import { Api } from './api'
import { control } from './api'

/** Everything the test host reports about its fake world and its clock. */
export interface HostState {
  engine: { held: number; hold: boolean; adds: number; addsByRelease: Record<string, number>; resumedAdds: number; payloadFiles: number }
  walks: { stalled: boolean; waiting: number }
  landings: { stalled: boolean; waiting: number }
  providerDown: boolean
  providerCalls: number
  indexerStalled: boolean
  indexerCalls: number
  clockOffsetMinutes: number
  copyOnly: boolean
}

export const hostState = () => control<HostState>('GET', '/state')

/** How often the transfer engine has been asked for a release since the host started. */
export const addsOf = async (release: string) => (await hostState()).engine.addsByRelease[release] ?? 0

/** Lets time pass for every wait the product computes: backoffs, retry times, "not moving since". */
export async function advanceClock(minutes: number): Promise<void> {
  await control('POST', '/clock/advance', { minutes })
}

/**
 * The scheduler wakes its jobs on the real clock, so a job that is a quarter of an hour away is made due
 * now. The sweep that looks for what is still missing is the one a goal waits for after a search nobody could answer.
 */
export async function runSweep(): Promise<void> {
  await control('POST', '/scheduler/due', { job: 'monitoring.evaluate-missing' })
}

/** The look at every goal in progress, which asks for the searches that have come due. */
export async function runSupervision(): Promise<void> {
  await control('POST', '/scheduler/due', { job: 'acquisition.supervise-goals' })
}

/** The look at every transfer, which happens every half minute: totals and checkpoints are taken, seeding is taken up or ended. */
export async function runCheckpoints(): Promise<void> {
  await control('POST', '/scheduler/due', { job: 'downloads.checkpoint' })
}

/** Waits until the product has nothing queued or running: whatever it was going to retry on its own has been tried. */
export async function waitForQuietQueue(api: Api): Promise<void> {
  await expect
    .poll(
      async () => {
        const queue = await api.get<{ outboxPending: number; commandsByState: Record<string, number> }>('/api/operations/queue')
        return queue.outboxPending + (queue.commandsByState.Queued ?? 0) + (queue.commandsByState.Running ?? 0)
      },
      { message: 'the background queue to be idle', timeout: 60_000, intervals: [500, 1000] },
    )
    .toBe(0)
}

export interface AttentionItem {
  key: string
  kind: string
  severity: string
  title: string
  cause: string
  code: string | null
  since: string | null
  next: string
  nextAt: string | null
  action: { kind: string; label: string; target: string } | null
}

export interface Attention {
  count: number
  counts: Record<string, number>
  items: AttentionItem[]
}

export const attentionOf = (api: Api) => api.get<Attention>('/api/operations/attention')

/** Waits until nothing the product's own attention list names still needs a person. */
export async function expectAttentionClear(api: Api, timeout = 90_000): Promise<void> {
  await expect
    .poll(async () => (await attentionOf(api)).items.map((i) => `${i.kind}: ${i.title}`), {
      message: 'the attention list to clear by itself',
      timeout,
      intervals: [1000, 2000, 3000],
    })
    .toEqual([])
}

export interface Intent {
  id: string
  targetId: string
  workId: string
  state: string
  attemptCount: number
  selectedReleaseGuid: string | null
  lastFailure: { class: string; code: string | null; reason: string } | null
  nextAction: string
  nextActionAt: string | null
}

/** The goal of a work, once it has one. */
export async function intentOf(api: Api, workId: string): Promise<Intent | undefined> {
  return (await api.get<Intent[]>('/api/acquisition/intents')).find((i) => i.workId === workId)
}
