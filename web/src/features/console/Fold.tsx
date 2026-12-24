import type { ReactNode } from 'react'
import { ChevronRightIcon } from '@/ui/icons'

/**
 * A quiet fold for secondary detail inside a card. A native `<details>`, so it needs no script and is
 * announced as expandable. `Disclosure` is the page-level version and is too large to sit in a card.
 */
export function Fold({ title, hint, children }: { title: string; hint?: string; children: ReactNode }) {
  return (
    <details className="group border-t border-line-soft">
      <summary className="flex cursor-pointer select-none list-none items-center gap-2 py-2.5 text-sm text-muted transition-colors hover:text-fg [&::-webkit-details-marker]:hidden">
        <ChevronRightIcon className="size-4 shrink-0 transition-transform duration-150 group-open:rotate-90" />
        <span className="font-medium text-fg">{title}</span>
        {hint && <span className="hidden truncate text-meta text-faint sm:inline">{hint}</span>}
      </summary>
      <div className="pb-2 pl-6">{children}</div>
    </details>
  )
}
