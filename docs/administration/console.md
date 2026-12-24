# The console

**Administration** in the side bar opens the console: the pages that configure and diagnose the
installation. Only administrators can open it; the server refuses every console request from a member
account whatever the interface shows. A member who opens a console address reads *Administrators only*, the
same for a page that exists and for one that does not. An address nobody knows, in the console or anywhere else,
says *Page not found*, repeats the address and offers links to go on.

## System

| Page | What it is for |
|---|---|
| **System** | Where you land. The *setup checklist* while something is left; *Readiness* with a line of cause and next action for anything not healthy; *Storage*; *Backups*; *Pending work*; the *Build* with the steps to upgrade by hand; *New releases*, which is off until you turn it on (see [Hearing about new releases](upgrading.md#hearing-about-new-releases)); *Torrent egress*; and *Diagnostics*. Start here when something looks wrong. |
| **Operations** | The machinery behind automation: the *Backlog* of queued work, *Failed commands* (with **Retry**), *Scheduled jobs* and when they last ran, and the *Retention* policy that purges old records. |
| **Activity** | The activity log: who changed accounts, settings, indexers, channels, access, backups and cleanups, newest first. See [Diagnostics](diagnostics.md#the-activity-log). |
| **Settings** | Every setting that can be changed while Cinomni runs. See the [settings reference](settings.md). |

## Library

| Page | What it is for |
|---|---|
| **Collections** | Groups of titles, open to everyone or restricted to the accounts you grant, the rules that place titles in them, the order those rules are applied in, and placing one title by hand or releasing its pin. See [Users and access](users-and-access.md#collections). |
| **Wanted** | Monitored titles and episodes that are not in the library yet, with a **Search** button. An episode that has not aired is listed as unaired, not missing. |
| **Library folders** | Folders of films and series you already have: add one, scan it, review what each file was taken for, and add the files to the library. Also files that went missing. See [Adopt an existing library](adopt-an-existing-library.md). |
| **Imports** | Every import job: which files it matched, what it did to each (hardlink, copy, rename), and its history. Also *Library path repair*. See [Import and storage](import-and-storage.md). |
| **Trending** | An optional list that adds TMDB trending titles to the catalog, unmonitored. Off until you enable **Add trending titles** in Settings → Catalog. |

## Acquisition

| Page | What it is for |
|---|---|
| **Indexers** | Where releases are searched for. See [Indexers](indexers.md). |
| **Profiles** | Quality cutoff and upgrades per profile, and the list of blocked releases. See [Profiles and decisions](profiles-and-decisions.md). |

## Notifications and people

| Page | What it is for |
|---|---|
| **Channels** | Discord and webhook destinations for notifications. See [Notifications](notifications.md). |
| **Users** | Accounts, roles and permissions. See [Users and access](users-and-access.md). |

## Activity

**Activity** sits next to **Administration** in the side bar. This is not the activity log; that is **Console → Activity**. It shows each title Cinomni is trying to
acquire (its *intent*), every attempt, the download with its progress, and the state history, so
you can see what is happening and why. Downloads can be paused, resumed and retried from there. See
[Downloads](downloads.md). Each group says how many titles are in it and shows the newest 50; **Show older** loads
the next ones. A title with a transfer or a release waiting to start is always shown, however old it is.

For a title in the middle of a download or an import, an administrator can **cancel the attempt**
(`POST /api/acquisition/intents/{id}/cancel-attempt`; the transfer is removed unless another title still needs it, and the
release is not held against: `?excludeRelease=true` says it was bad), or **choose another release** (*Choose another release* in
the attempts window) in any state. A title that gave up is searched again only once somebody presses **Retry now**. A release a failed attempt put
out of reach of a title is listed by `GET /api/decision/targets/{id}/exclusions` and offered again with
`DELETE /api/decision/exclusions/{id}`.

Under each title Activity says what it last ran into, with a badge for whose fault it was (*The release*: another one is
looked for; *This installation* or *An indexer*: the same thing is tried again; *Stopped by a person*), what it does
next and when. A release chosen but not yet handed to the download client is shown under its title with its cause
and the next try. In the attempts window, *Retry now* reopens a title that gave up, *Cancel this attempt* calls off
the download or import in progress (tick the box only when the release itself is bad), and *Releases held back* lists
what a failed attempt put out of reach, each with *Let it back in*.

**Needs attention** is the first panel of **System**, and **Administration** carries its count in the navigation. It
reads `GET /api/operations/attention`, which lists everything that needs a person, most urgent first, with the cause, since when,
what happens next by itself and what to do: titles that gave up, imports waiting for a decision, downloads that do not
move, indexers that are down, a disk that takes no writes, a configured library that overlaps an adopted folder, a
failing backup, a newest backup that failed its check or whose files are gone, and failed background tasks. A failed
background task is given a fresh set of attempts with its **Retry** button there or in **Operations → Failed commands**
(`POST /api/operations/commands/{id}/retry`); it is in the activity log. Each row has a link to the page that deals
with it. An empty panel says nothing needs you.

**Imports** lists each job with its reason and when it is tried again. Open one to retry it, say what its files are
(the film itself, or the episodes of one season) or discard it, with or without deleting the downloaded files.

## Live updates

Pages update on their own as things change on the server (downloads progress, imports finish, new
requests arrive). There is no need to reload.
