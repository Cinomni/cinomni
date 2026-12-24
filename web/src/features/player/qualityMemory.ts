/**
 * The quality a viewer picked on this device, remembered per account: a phone on mobile data and a
 * television on the home network want different things, and two people sharing a browser want their own.
 * Only the choice is stored; whether it is offered for a file is still the server's call.
 */
const KEY_PREFIX = 'cinomni.player.quality.'

export function readQuality(userId: string | null | undefined): string | undefined {
  if (!userId) return undefined
  try {
    const stored = localStorage.getItem(KEY_PREFIX + userId)
    return stored && stored !== 'original' ? stored : undefined
  } catch {
    return undefined
  }
}

export function writeQuality(userId: string | null | undefined, quality: string): void {
  if (!userId) return
  try {
    if (quality === 'original') localStorage.removeItem(KEY_PREFIX + userId)
    else localStorage.setItem(KEY_PREFIX + userId, quality)
  } catch {
    // Blocked storage only costs remembering the quality.
  }
}
