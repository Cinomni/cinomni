import { cn } from '@/lib/cn'
import { PauseIcon, PictureInPictureIcon, PlayIcon } from '@/ui/icons'

interface PictureInPictureControlsProps {
  paused: boolean
  onTogglePlay: () => void
  /** Closes the window and puts the picture back in the player. */
  onReturn: () => void
}

const BUTTON =
  'inline-flex size-10 items-center justify-center rounded-full bg-black/60 text-fg backdrop-blur transition-colors hover:bg-accent hover:text-on-accent focus-visible:outline-2 focus-visible:outline-accent'

/**
 * The controls of a Document Picture-in-Picture window, which has none of its own: play or pause, and
 * back to the player. They cover the whole window so they show while the pointer is anywhere over it,
 * while one of them has focus, and while the film is paused.
 */
export function PictureInPictureControls({ paused, onTogglePlay, onReturn }: PictureInPictureControlsProps) {
  return (
    <div
      className={cn(
        'fixed inset-0 flex items-end justify-center transition-opacity duration-200 hover:opacity-100 focus-within:opacity-100 motion-reduce:transition-none',
        paused ? 'opacity-100' : 'opacity-0',
      )}
    >
      <div className="flex w-full justify-center gap-3 bg-linear-to-t from-black/70 to-transparent p-3">
        <button type="button" onClick={onTogglePlay} aria-label={paused ? 'Play' : 'Pause'} className={BUTTON}>
          {paused ? <PlayIcon className="size-5 translate-x-px" /> : <PauseIcon className="size-5" />}
        </button>
        <button type="button" onClick={onReturn} aria-label="Back to the player" title="Back to the player" className={BUTTON}>
          <PictureInPictureIcon className="size-5" />
        </button>
      </div>
    </div>
  )
}
