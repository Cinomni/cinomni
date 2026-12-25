import { useQuery } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { administrationApi } from '@/api/endpoints'
import { useAuth } from '@/auth/useAuth'
import { MediaPoster } from '@/components/media/MediaPoster'
import { MediaRail } from '@/components/media/MediaRail'
import { setupQueryKey } from '@/features/console/SetupChecklistCard'
import { errorMessage } from '@/lib/api'
import { ApertureMark } from '@/ui/Brand'
import { ButtonLink } from '@/ui/Button'
import { ErrorState } from '@/ui/ErrorState'
import { FilmIcon, TvIcon } from '@/ui/icons'
import { SkeletonHero, SkeletonRail } from '@/ui/Skeleton'
import { HomeHero } from './HomeHero'
import { ContinueTile, UpcomingStub } from './HomeTiles'
import { useHomeData } from './useHomeData'

/**
 * Where the app opens: what to watch next, what just arrived, what is coming. Each row is its own
 * query, so one slow or failed source leaves the others standing; only the newest titles — without
 * which there is nothing to open on — take over the page when they fail. Each asks for what its row shows,
 * so the page costs the same whatever the size of the library.
 */
export function HomePage() {
  const { user } = useAuth()
  const isAdmin = user?.isAdministrator ?? false
  const { recent, progress, calendar, trending, continueItems } = useHomeData(isAdmin)
  const upcoming = calendar.data ?? []
  const today = new Date()

  if (recent.isPending) {
    return (
      <div className="space-y-10 pb-12">
        <SkeletonHero label="Loading your home page" />
        <SkeletonRail label="Loading recently added" />
      </div>
    )
  }

  if (recent.isError) {
    return (
      <div className="gutter py-16">
        <ErrorState
          title="Your library couldn't be loaded"
          message={errorMessage(recent.error)}
          onRetry={() => void recent.refetch()}
        />
      </div>
    )
  }

  const { featured, items } = recent.data
  if (!featured) {
    return <WelcomeState isAdmin={isAdmin} canRequest={user?.permissions?.canRequest ?? false} />
  }

  return (
    <div className="pb-12">
      <h1 className="sr-only">Home</h1>
      <HomeHero work={featured} continueItems={continueItems} />

      {/* Positioned, or the hero it overlaps is painted over the first heading. */}
      <div className="relative -mt-4 space-y-12">
        {progress.isError ? (
          <RailNotice title="Continue watching" onRetry={() => void progress.refetch()}>
            {errorMessage(progress.error, 'Your viewing progress could not be read.')}
          </RailNotice>
        ) : (
          continueItems.length > 0 && (
            <MediaRail
              title="Continue watching"
              items={continueItems}
              itemKey={(item) => item.assetId}
              shape="landscape"
              renderItem={(item) => <ContinueTile item={item} />}
            />
          )
        )}

        <MediaRail
          title="Recently added"
          items={items}
          itemKey={(work) => work.id}
          shape="posterLarge"
          seeAllHref="/library?sort=added"
          renderItem={(work) => <MediaPoster work={work} />}
        />

        {calendar.isError ? (
          <RailNotice title="Upcoming" onRetry={() => void calendar.refetch()}>
            {errorMessage(calendar.error, 'The airing schedule could not be read.')}
          </RailNotice>
        ) : (
          upcoming.length > 0 && (
            <MediaRail
              title="Upcoming"
              description="Monitored episodes airing in the next two weeks"
              items={upcoming}
              itemKey={(entry) => entry.id}
              shape="landscape"
              seeAllHref="/calendar"
              renderItem={(entry) => <UpcomingStub entry={entry} today={today} />}
            />
          )
        )}

        {trending.length > 0 && (
          <MediaRail
            title="Trending"
            description="From your import lists, already in the library"
            items={trending}
            itemKey={(work) => work.id}
            seeAllHref="/console/import-list"
            renderItem={(work) => <MediaPoster work={work} />}
          />
        )}
      </div>
    </div>
  )
}

/** A rail that could not load: its heading stays, so the page does not silently lose a row. */
function RailNotice({ title, onRetry, children }: { title: string; onRetry: () => void; children: ReactNode }) {
  return (
    <section className="gutter">
      <h2 className="text-section text-fg">{title}</h2>
      <p role="alert" className="mt-2 flex flex-wrap items-center gap-3 text-meta text-muted">
        <span>{children}</span>
        <button type="button" onClick={onRetry} className="text-accent underline-offset-4 hover:underline">
          Retry
        </button>
      </p>
    </section>
  )
}

/** The first run: an empty library explains what the app does and offers the first step. */
function WelcomeState({ isAdmin, canRequest }: { isAdmin: boolean; canRequest: boolean }) {
  const verb = isAdmin ? 'Add' : 'Request'
  // Only an administrator can ask the installation whether it can download at all.
  const setup = useQuery({ queryKey: setupQueryKey, queryFn: administrationApi.setup, enabled: isAdmin })
  const playbackOnly = setup.data?.playbackOnly ?? false
  return (
    <section className="gutter flex min-h-[70vh] flex-col items-start justify-center py-16">
      <ApertureMark className="size-12 text-accent" />
      <h1 className="mt-6 max-w-xl text-title text-fg sm:text-display">Your library is empty</h1>
      <p className="mt-4 max-w-lg text-body text-muted">
        {isAdmin
          ? playbackOnly
            ? 'Nothing is in the library yet. This installation only plays media you already have: the setup checklist shows how to get your own files in.'
            : 'Nothing is in the library yet. The setup checklist shows what is left to do, starting with getting your own media in. You can also add a movie or a series and Cinomni will find it, download it and import it.'
          : canRequest
            ? 'There is nothing to watch yet: the administrator is still setting up the library. You can already request a movie or a series; once it is approved it appears here, ready to play.'
            : 'There is nothing to watch yet: the administrator is still setting up the library. Titles appear here as soon as they are added, so come back later.'}
      </p>
      {isAdmin && (
        <div className="mt-8">
          <ButtonLink to="/console" size="lg">
            Open the setup checklist
          </ButtonLink>
        </div>
      )}
      {(isAdmin || canRequest) && !(isAdmin && playbackOnly) && (
        <div className="mt-4 flex flex-wrap gap-2">
          <ButtonLink to="/add" size="lg" variant={isAdmin ? 'subtle' : 'primary'} icon={<FilmIcon className="size-5" />}>
            {verb} a movie
          </ButtonLink>
          <ButtonLink to="/add/series" size="lg" variant="subtle" icon={<TvIcon className="size-5" />}>
            {verb} a series
          </ButtonLink>
        </div>
      )}
    </section>
  )
}
