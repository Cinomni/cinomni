# Changelog

What changed between releases, for somebody who runs Cinomni rather than develops it. It records the
things that change a decision (what is new, what behaves differently, what an upgrade needs you to
do), and not every commit. [ROADMAP.md](./ROADMAP.md) is the other half of the picture: it says where
the project is going and what it deliberately does not claim.

Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versioning: [SemVer](https://semver.org/),
under the rules in *Versioning* below.

## Unreleased

### Fixed

- **A film with 5.1 sound plays in the browser.** Most AC-3 and DTS films have their rear speakers at the sides, and
  their converted sound named that layout in a way browsers refuse, so the player showed neither picture nor sound.
  It affected every earlier release that kept surround sound. If you limited the sound to two channels because of
  it, you can set *Maximum audio channels* back to the original.
- **The player stops and says so when the browser cannot play a stream.** It tried to recover again after every
  segment, for ever, over a black picture. Now it opens the stream again a few times and then offers to retry.
- **A file that was gone before you upgraded is reported as missing.** What a version without library folders had
  imported stayed available when its file had been deleted before the first scan, and could not be played. The next
  scan of the library marks it, and a copy you have in an adopted folder takes over. A library folder that is
  empty still has to be confirmed under *Library folders* first.
- Starting a playback through the API without saying what the player can play is a 400 with a reason, not a 500.

## [0.1.0-alpha.6] - 2026-12-25

**Your own library where it is, an installation that explains itself, and failures that mend themselves.** A folder
of films and series you already have can be adopted without moving a file. The System page says what is wrong, why
and what to do, takes and checks backups, and can tell you when there is a new release. A download or an import that
fails for a reason of the installation waits and goes on by itself. The player offers the next episode, reconnects,
and starts where you left it. Still an alpha: read *Versioning* for what that promises.

**Known gaps in this alpha:**

- It was tested with generated films. Nobody has yet sat through a real film, a real series and a real 4K HDR
  source with it.
- In a browser it is tested in full with Chromium, on a computer and at the size of a phone. The same journeys were
  run in the Linux build of WebKit, the engine behind Safari, and the playback ones in Firefox. No physical phone,
  television or Safari has been tried.
- The upgrade from 0.1.0-alpha.5, and the way back, were rehearsed on isolated installations, not yet on one in use.
- The results on real GPUs were measured on the previous image and have not been repeated on this one.
- The VPN drill passed against a tunnel built for it on the same machine, not against a commercial provider.
- Usenet downloads only an NZB that is already a video file. Nothing is repaired or unpacked.
- In Safari and Firefox, picture-in-picture of a film played as it is, or repackaged, still shows the bars the file
  carries: neither lets a page put anything but the bare video in its window. A converted stream shows none.
- When nothing proves that Cinomni put a file in the library, it stays there as an extra copy for you to delete. That
  includes an imported file that was copied or restored without its date.

### Upgrade notes

**Before you start**

- Take a backup, check it and copy it off the machine. An older version is never started on an upgraded
  database: going back means restoring that backup with the version it came from. The steps are in
  [upgrading](docs/administration/upgrading.md).
- Upgrade the application and the sidecar together. Seeding only survives when both are this version.
- The runtime image grows from about 1.07 GB to about 1.40 GB: most of it is Mesa's Vulkan drivers.

**What behaves differently afterwards**

- **Downloads, imports and new conversions wait when their disk is nearly full.** Free space is now measured on
  the volume each folder is really on, and reported low below **Free space floor** (default 5 GiB). An
  installation that has been running with less than that on its media disk will find its downloads paused: free
  space, or lower the floor in Settings → Storage. A backup refuses to start below it, with the reason
  `backup.storage_low`.
- **The library is compared with the disk once a day**, the first time within minutes of the upgrade. A file
  that was deleted by hand is then shown as missing instead of failing when somebody plays it, and a video that
  was put there by hand is listed for review. Nothing on the disk is moved, renamed or deleted by it. *Library
  folder scan* (Console → Settings → Import, `Import:LibraryFolders:ScanInterval`) changes how often it runs, and
  zero turns it off. A scan that could not run because the folder was not there yet (a disk that was not mounted
  at boot) is tried again within fifteen minutes.
- **The recycle folder receives more.** A better version now sends the imported file it replaces there also when the
  two have different names. It keeps everything by default; if you have set *Recycle folder retention (days)*, those
  files are deleted after that time too, counted from the day they were moved there.
- **The library folder is marked.** Cinomni puts a small file, `.cinomni-library`, in it on the first start, and writes
  nothing to a folder that has neither the mark nor the files on record. Keep the library's disk mounted during that
  start. After moving the library to a new, empty disk, confirm it in Console → Library folders.
- **A file is deleted or set aside only if it still is what an import landed.** One that was edited, or copied back
  without its date, stays. Copy a library with its dates (`cp -a`, `rsync -a`).
- **A backup is refused when its folder holds none of the backups made before**, which is how it looks when its drive
  is not mounted. If the folder was changed or emptied since the last backup, accept it on the backup card before you
  rely on `backup create`, which has no option for it.
- The first start compares what the catalogue says is available with what the library can play. An episode that an
  earlier version left without a file stops being shown as available.
- An import that was waiting for an administrator after five restarts stays as it is. One that was still pending
  is tried again with the first round after the start, and from then on by itself. A failure recorded before the
  upgrade keeps counting as the release's fault, which is what it meant.
- Signed-in sessions are not affected, but accounts reset by an administrator must change their password before
  using anything else.
- The activity log keeps 365 days by default (`retention.operations.auditRetention`). The setting history that was
  kept for ever now ages out on the same window.

**If you convert video on a GPU**

- **The image moved to Ubuntu 26.04 and FFmpeg 8.0.1.** Every encoder, decoder and filter comes from the new
  FFmpeg, and the GPU drivers in the `-hwaccel` image are 26.04's. After pulling the new image, open the Console
  and press *Run hardware test* (or restart), so the hardware the server uses is the hardware the new build
  actually passed. The GPU results recorded in DEPLOYMENT.md section 9 were measured on the 24.04 image and have
  not been repeated on this one.
- With `docker-compose.nvidia.yml`, the container now also asks the NVIDIA toolkit for the `graphics` capability,
  which brings the driver's Vulkan implementation; recreate the container so it applies.

**If you wrote your own compose file or use the API**

- Prepared copies are kept under `/data/prepared` (`Playback:PreparedRoot`). With the packaged
  `docker-compose.yml` that is inside the data mount, next to the library, and the image creates it. A compose
  file of your own needs `Playback__PreparedRoot` only if you want them somewhere else; start-up refuses a path
  that overlaps the library, the download staging area, the transcode root or the backups.
- `identity reset-password --password-stdin` now refuses an empty standard input instead of setting a password
  nobody sees.
- `relativePath` of a media version is now `null` for members; administrators still receive it.
- `GET /api/metadata/search` now requires the right to request.

**The database**

- Twenty-two migrations run on the first start, before the application serves anything. They add tables and
  columns and remove nothing. Two write to rows that were already there: a title you had finished gets the time of
  its last report as the time it was finished, and a download that is no longer transferring stops showing the last
  speed it had. After the start, resume points written before they recorded their title are stamped with it, so
  members' older progress shows again.

### Added

**A library you already have**

- **A library you already have can be adopted where it is.** An administrator names a folder of films and
  series; Cinomni reads it, says what it believes each file is, and adds to the library what is accepted.
  The folder is only ever read: nothing in it is moved, renamed, changed or deleted, not when a title is
  removed with its files, not by an upgrade and not by a path repair, so it can be mounted read-only.
  Adopting something never starts a search or a download.
  - A file is accepted without a question only for a provider id in its name or `.nfo`, or for its exact
    title and year. Everything else waits for a person, with the reason and what it might be. What a person
    decides is kept by every later scan. Films can be adopted by their file name when no metadata provider
    is configured; series need one (TVmaze needs no key).
  - A second copy or another edition is listed beside the one that plays, and can take its place. Links are
    not counted as copies.
  - A later scan only opens what is new or changed, follows files that were renamed or moved, and carries on
    where it was if it is interrupted.
  - Each scan lists what it skipped under the reason for it: too small, a sample or a trailer by its name, hidden,
    still being copied, a link, not a video. That is where to look when a film does not appear.
  - The page is **Console → Library folders**: add a folder (the ones under `/media` are suggested), watch
    the scan, correct what a file was taken for with a search, add the files, and confirm a mass
    disappearance. A title whose file is missing says so and what to do. The optional
    `docker-compose.media.yml` overlay mounts `CINOMNI_MEDIA_DIR` read-only at `/media` in the application
    container only; [the guide](docs/administration/adopt-an-existing-library.md) walks through it.
  - The library Cinomni writes to and the folders it only reads never overlap, not even when `Import:LibraryRoot`
    is changed by hand afterwards. Nothing is then written there, not by the start either; imports wait with
    `import.library_conflict`, *Needs attention* says what to do, and everything goes on once it is corrected.
- **A file that disappears is shown as missing, and comes back by itself with everybody's progress.** It is
  not downloaded again, and every poster, list and title page says *File missing* rather than *Not downloaded*; the
  library can be filtered by it. When a folder cannot be read, or many files are gone at once, nothing is marked
  until an administrator says it is true: an unmounted disk does not empty the library.

**Setting up and running the installation**

- **The System page is the operator's summary.** It opens with the first-run checklist while something is left
  (with **I only want to play my own media**, which leaves the acquisition steps out), then readiness with a
  line of cause and next action for anything not healthy, storage with free space and what Cinomni holds (and a
  previewed, confirmed way to empty the recycle folder), backups (age, whether it was checked, last failure and what
  to do, **Back up now**, **Check this set**, what is not covered), pending work, the version with the steps to upgrade by hand, and a
  diagnostic export that shows the whole file before it is saved. A new **Activity** page lists the activity log.
  An administrator who opens Home with an empty library is pointed to the checklist.
- **Cinomni can tell you when there is a new release, if you ask it to.** The check is off by default, and while it
  is off no request is made. Choose a channel in **Settings → Updates**: *Stable* (finished releases), *Beta* (also
  `beta` and `rc`) or *Alpha* (everything). Once a day Cinomni then asks GitHub which of its releases exist, and
  **System → New releases** shows the version you run, the newest in the channel, when the last check worked or why
  it did not, the release notes and the steps to upgrade: a checked backup first, then Compose by hand. **Check now**
  asks at once. Nothing about your installation is sent and nothing is downloaded or installed.
  `Updates__Channel` in the environment fixes the choice.
  [Networking](docs/administration/networking.md#what-cinomni-connects-to) lists everything the application connects to.
- **Playback-only stack.** `docker-compose.playback-only.yml` starts only PostgreSQL and the application, with no
  sidecar, indexer egress guard or FlareSolverr; `docker-compose.yml` is unchanged. Compose still needs some text
  for `CINOMNI_TORRENT_EGRESS` and `CINOMNI_SIDECAR_CONTROL_TOKEN` (it reads every file before merging them), so
  the overlay is documented with `none` and any text for them.
- **`scripts/init-env.sh` writes the first `.env`.** It generates the database password, the sidecar token and the
  secret key, records the account the containers run as, creates the data folders, asks (or takes a flag) for
  playback only or acquisition and for the egress decision, never overwrites an existing file and writes it
  readable by its owner only. Tested in CI by `tests/scripts/init-env-tests.sh`.
- **A storage report, with the numbers that matter before a disk fills.** `GET /api/operations/storage`
  shows, per area (library, downloads, conversions, prepared copies, backups), free space, the floor, and
  what Cinomni itself holds there, counted once when a download and its library copy are hard links. The
  recycle folder and prepared copies are listed on their own. It carries labels, never paths. The sizes come
  from a walk that runs in the background, so asking is cheap; `POST /api/operations/storage/refresh` asks for
  a new one.
- **A full volume is reported, and what writes to it waits.** A volume below the floor reports low;
  downloads are paused, imports are put off and backups are refused until it has a margin above the floor, so a
  disk hovering at the limit does not flap, and a new conversion or prepared copy is refused. A volume that cannot be read is reported as unreadable rather than as full.
  `Storage:SimulatedFreeBytes` lets an operator rehearse this without filling a disk; it is refused unless
  `Storage:AllowSimulation=true`, and the host says so at start while it is on.
- **Backups from the console's API.** `GET /api/operations/backup` shows the state of the newest backup (taken,
  checked and good, failed its check, or its files gone), the last one that was checked and found good, the last
  failure (with a reason code and what to do next), recent runs and each backup set with its verification. It says
  that it cannot know whether a restore was ever done, because one runs with the application stopped;
  `POST /api/operations/backup` starts one (202; 409 while one is running) and
  `POST /api/operations/backup/{name}/verify` checks one. A verification is stored with who ran it. No path,
  connection detail or download is exposed.
- **An activity log.** Account changes, first-run setup, indexers, notification channels, credentials (never
  their value), collection access, backups, setup decisions and recycle clean-ups are recorded with who did
  them, together with setting changes, in one list: `GET /api/operations/audit` (administrators, paged). A line
  is written in the same transaction as the change it describes, so a change whose line cannot be written is not kept.
- **A diagnostic report to attach to a request for help.** `GET /api/operations/diagnostics` is built from an
  allow-list: version, uptime, readiness, storage states, backup status, queue depth, failed commands by type
  with error codes only, jobs, setting keys with where they come from and whether they are set, hardware
  flags, egress mode and counts. It contains no secret, path, address, name, e-mail or title.
- **A first-run checklist computed from what is true.** `GET /api/operations/setup` lists the steps (storage,
  secret storage, metadata, backups, second factor, library, sources, download engine, quality profile,
  subtitles) as done, to do, skipped or unavailable, with a reason and where to go. `PUT /api/operations/setup/{step}`
  skips or restores one; `playback_only` skips the whole acquisition side at once and can be undone. A step is
  never done because of a stored flag. An installation started with `Downloads:Engine=None` already counts as
  playback only: its acquisition steps are left out without anyone pressing the button. Choosing it on an
  installation that has an engine stops an engine nobody uses from being reported as a fault, until something is
  acquired again.
- **Playback-only installations.** With `Downloads:Engine=None` no download engine or sidecar is configured,
  readiness is healthy, nothing polls an engine, and anything that would find or download media answers
  `downloads.not_configured` (`GET /api/system/acquisition` says so too). Without the key nothing changes.
- **The recycle folder can be seen and emptied.** `GET /api/imports/recycle` shows what is set aside, with
  names relative to the folder, and what a purge older than N days would remove;
  `POST /api/imports/recycle/purge` removes it. Only files inside the folder are touched, links are skipped,
  and the purge is in the activity log. `storage.recycleRetentionDays` (default 0, keep everything) opts in to
  a daily clean-up.
- **`scripts/init-env.sh --media <folder>`** reads a folder of films and series you already have, where it is,
  in both modes and in the questions the script asks. It refuses a folder that does not exist, is not a full
  path, or is, holds or sits inside the data or backup folder, and writes `CINOMNI_MEDIA_DIR` and
  `docker-compose.media.yml` into `COMPOSE_FILE`. The script now writes every overlay it knows (playback
  only, VPN, media) to `COMPOSE_FILE`, and the guides recommend that way everywhere: a `-f` on the command
  line replaces it.

**When something fails**

- **A failure says whose fault it was, and only a bad release is held against the release.** Every download
  or import that fails now carries a reason with a stable code and a class: the release, this installation
  (disk, mount, engine, network), the indexer, or a person. A full disk or an engine that was restarting no
  longer uses up a title's attempts or blocks a good release; the same title is tried again after five
  minutes, then after longer, up to every six hours. `GET /api/acquisition/intents` says what went wrong
  last, how often, and what happens next and when.
- **Downloads pause when their disk is full or gone, and go on by themselves.** They keep their progress and
  say why; seeding goes on, a download you paused stays paused, and nothing fails or is searched for again.
  A release chosen meanwhile waits: `GET /api/downloads/waiting` lists those with what each waits for.
- **Imports wait instead of failing.** With the library or the downloads disk away, too little space, or
  ffprobe missing, an import says what it waits for and tries again after a minute, then after longer, up to
  every hour. No restart is needed when the disk comes back.
- **An administrator can decide about an import.** `POST /api/imports/{id}/retry` tries it again,
  `/rematch` says which film or episodes its files are, and `/discard` gives it up, with or without deleting
  the downloaded files. Files a torrent still has to seed go when its seeding limit is met. Each decision is
  in the activity log. Console → Imports has the buttons: *Retry now*, *Say what the files are* and *Discard*.
- **A conversion is refused on a full disk, and Direct Play is not.** Below the free-space floor a video that
  needs converting answers `503` with `playback.storage_low` and a message saying why; a video that plays as it
  is, and the conversions already running, are not touched. A new prepared copy is not begun either.
- **An administrator can call off an attempt or choose another release, and a title that gave up stays quiet
  until retried.** `POST /api/acquisition/intents/{id}/cancel-attempt` stops the download or import in progress
  (the transfer is removed unless another title still needs it, and the release is held against only with
  `?excludeRelease=true`). Choosing a release by hand now works whatever the title is doing, and answers `409`
  with the reason when it cannot. A download in flight is also let go of when its title was met another way.
  `GET /api/decision/targets/{id}/exclusions` and `DELETE /api/decision/exclusions/{id}` list and lift the
  releases a failed attempt put out of reach.
- **An indexer that is down is left alone, and a search says so.** After a failed search an indexer waits five
  minutes, then ten, up to six hours; a search lists which indexers failed or were left out, with a code and
  never the address. Three failures in a row mark it degraded. A search no indexer could answer no longer uses up
  the title's turn: it is asked again at the next regular search.
- **Background tasks are retried for longer where it pays.** Commands that wait on the engine, a disk or a mount
  get 12 attempts with waits up to half an hour instead of 5 and 5 minutes. `POST
  /api/operations/commands/{id}/retry` gives a failed one a fresh set, recorded in the activity log.
- **One list of what needs a person.** `GET /api/operations/attention` gathers titles that gave up, imports
  waiting for a decision, downloads that do not move, indexers that are down, a disk that takes no writes, a
  failing backup and failed background tasks, each with its cause, since when, what happens next and what to do.
  Administrators get one notification for each, raised once and removed when the cause is gone. The list is the
  *Needs attention* panel at the top of Console → System, and a count on *Administration* in the navigation.
- **The console shows what waits, what failed and what happens next.** Activity says under each title what it last
  ran into, whose fault that was (the release, this installation, an indexer or a person), what it does next and
  when. Its attempts window has *Retry now*, *Cancel this attempt*, *Choose another release* and the releases held
  back, each of which can be let back in. A download held by the disk or not moving says so on its row. Wanted
  shows the goal behind each missing title, Indexers shows how each has answered real searches with a *Test now*
  button, and Operations has *Retry* on a failed command. *Settings → Downloads* has the stall and magnet timeouts.
- **A stalled download says since when, and when it is given up.** The stall timeout can be changed while
  Cinomni runs (`downloads.stallTimeout`). A magnet link that never says what it contains is given up after
  two hours instead of a day (`downloads.metadataTimeout`, `Downloads__Transfers__MetadataTimeout`).

**Watching**

- **Watched state you can trust, and the next episode.** A finished title watched again and left half
  way is resumable again and shows in Continue watching, without losing how many times you finished it;
  a finished title starts from the beginning. You can mark a film, an episode or a season as watched or
  unwatched, and the server decides what is resumable. The next episode follows what you watched
  (skipping episodes the same file covers, and specials only follow specials), `GET
  /api/playback/next-after/{assetId}` answers what comes after a file, and Continue watching names the
  episode and carries a finished series to its next one. A watch history lists what you watched, with
  removal. Audio and subtitle choices travel between episodes by language, subtitles off is remembered,
  and your defaults (audio language, subtitles, autoplay) are saved per account. A late progress report
  from an older session no longer moves a newer position back, and a file missing from disk is reported
  as such before any session or conversion starts.
- **Everyday viewing in the player and the pages around it.** At the end of an episode a card offers the
  next one with a ten-second countdown, **Play now** and **Cancel**; cancelling means it never starts by
  itself for that episode, and starting it afterwards opens it exactly once. A film or the last episode
  gets an honest end with **Play again**. Series have previous and next episode buttons (**P**, **N**) and a
  **Next episode** button in the last minute and a half. The position is also sent when a seek settles,
  when the tab goes to the background and when the page is left, so a closed tab loses nothing; reports are
  numbered so a late one cannot undo a newer one. A dropped connection, a restarted server or a closed
  session shows **Reconnecting…** and resumes at the same place with the same tracks, with bounded, spread
  waits and an immediate try when the network returns; only then does the failure screen with **Retry**
  appear. The server's `previous-before` answer (`GET /api/playback/previous-before/{assetId}`) feeds the
  previous button. A 4K video held to a lower height says so in one dismissible line.
- **Marking, starting over and history in the interface.** Every account can mark a film, an episode or a
  season watched or unwatched, start a title from the beginning (**Start from the beginning** next to
  **Resume**), and see **Play again** and a **Watched** tick where it applies; Continue watching tiles
  show **S02E03 · Resume at 12:10** or **Next: S02E04**. **Your account → Playback** holds the audio
  language, subtitles and autoplay defaults; **Watch history** lists and removes entries. The quality
  picked in the player is remembered on that device, per account.
- **The library keeps its view in the address.** Search, kind, availability, genre, collection and sort
  are in the URL; Back and reload bring them back with the pages loaded and the scroll position.
- **Dolby Vision colour is read from the file's own metadata.** Profile 5 no longer converts with the
  wrong colours. The hardware test now looks for FFmpeg's `libplacebo` filter and a Vulkan device,
  tries a GPU before the CPU, and converts a generated HDR picture on it. When that passes, every Dolby
  Vision source in a conversion, whatever its profile, has its colour read from its metadata and brought
  to SDR in one pass, and the plan names the device. A file whose profile could not be read is no longer
  guessed at. Beside a VAAPI encoder that shape is tested separately; where it fails, the conversion runs
  on the CPU encoder and the plan says why. A picture subtitle is drawn on the converted picture, not on
  the base layer. `Playback:HardwareAcceleration:VulkanDevice` can name the device, and the Console's
  *Transcoding hardware* panel shows *Dolby Vision colour*, the device, and the reason when it is not
  available. On a GPU the conversion keeps up easily; a CPU-only host converts it well below real time.
- **A 4K HDR film plays on the CPU at the default limits.** A stream the server cannot convert as fast
  as it plays still stops after a minute, but now it also asks for a *prepared copy*: the film is
  converted again in the background, at the lowest CPU priority and one film at a time, into an MP4
  that every browser plays as it is (H.264, AAC, SDR, 1080 lines by default). The viewer is told when it
  should be ready, and so is anyone who presses play in the meantime, instead of a conversion that
  would fail the same way. Once it is ready the film starts at once, and the plan says it is playing the
  copy and why the copy exists. The picture is converted in six-second pieces that a restart or a stop
  for memory does not lose, and the sound is added in one pass at the end. Copies live under
  `/data/prepared`, within *Prepared copy space* (Console → Settings → Playback, 100 GB by default):
  the copy played longest ago makes room first, never one played in the last 12 hours, and a copy whose
  film leaves the library goes with it. Turning *Prepared copies* off stops new ones from being made;
  the ones already made still play. Console → Settings → Playback lists every copy, how far along it is
  and the space it takes, and can remove one. A viewer who picks a picture subtitle still gets a live
  conversion, which a copy cannot replace.

**Household accounts**

- A title hidden from an account now reads as missing everywhere: playback progress, sessions, watch
  states and the rest answer exactly as they do for an id that does not exist. A test fails the build
  when a route that takes a work does not go through the access service.
- Administrators can set a temporary password or clear the second factor of another account (including
  another administrator, never their own). Both end every session, force a password change and tell the
  member at next sign-in. `identity reset-password` and `identity reset-two-factor` do the same from the
  command line when the only administrator is locked out; DEPLOYMENT.md replaces the hand-written SQL.
- Disabling an account ends its sessions and playback at once; enabling it does not revive them.
- Members can list their own sessions (browser and system family only, no address), sign one out, or
  sign out all others. Administrators can sign an account out everywhere.
- Requests: the open-request limit holds under concurrent submissions, approve and reject have one winner,
  asking twice for the same title is harmless, and a duplicate never says who asked. Members are told in
  their own inbox how their request came out.
- The web app has the matching screens: Reset password, Reset two-step sign-in and Sign out everywhere
  on each account in Users (the temporary password is shown once), a screen that asks a recovered
  account for a new password before anything else, Your account lists where you are signed in, and
  each request tells its member where it stands. Signing out returns the browser to the front page for
  the next account. The temporary password stays on screen until Done, a member whose session an
  administrator ended is told so on the sign-in screen, and Reset two-step sign-in is only offered for
  accounts that use it. A password and a two-step reset made before the member signs in are told together.

**For whoever checks the claims**

- **The VPN drop drill can be run without a VPN subscription, and it has passed.**
  `scripts/vpn-drill/` builds, next to the stack from your checkout, a WireGuard peer hosted on the same
  machine, a household router that a leak would really take, and a local tracker and seeder. Nothing
  leaves the machine. The pinned tunnel image runs unmodified apart from its default route, its
  internet checks and its self-restart, and the README says why. DEPLOYMENT.md section 8 records two
  runs. The first stopped at step 4 and found the defect under *Fixed*. The second ran all six steps
  with the tunnel's interface, its route and its container dropped in turn, two downloads in flight:
  - every drop held them;
  - every restore released them;
  - the negative control let go of what `block` had held;
  - removing the overlay freed them with nothing to repair by hand;
  - a router that carries a leak counted nothing reaching the swarm over the household's address.

  The runs also read the tunnel image's ruleset on a live stack. The control port is open on the local
  side only. gluetun restarts its own tunnel about 20 seconds after the interface goes down.

### Changed

- **Pages cost the same whatever the size of the library.** Home, search, Upcoming, Activity and the watch history
  read the whole catalogue each time and sent megabytes with a thousand films. Each now asks for what it shows:
  the newest titles, a page of results, the titles a row names. Activity shows the newest fifty of each group with
  **Show older** and the true total, and search answers from the server with titles that begin with what you typed
  first. Answers also travel compressed, which cuts the web application itself to a third.
  [Performance and limits](docs/administration/performance.md) has what one machine was measured to do.
- **Messages call a setting by its name.** A refused value, a save that somebody else got ahead of and the activity
  log used its key; they now say what the settings page says. *Purge interval*, which three settings were called,
  is now a name of its own for each.
- **An import that waits because the library cannot be written to waits without a limit** and goes on by itself. Other
  waits still end after about a week, for an administrator to decide.
- **The runtime image is built on Ubuntu 26.04** (`aspnet:10.0-resolute`), with FFmpeg 8.0.1, libplacebo
  7.360 and Mesa's Vulkan drivers. Ubuntu 24.04's libplacebo (6.338) drew Dolby Vision with blocks and
  stripes that changed from run to run; 26.04's draws it right, so only libplacebo 7.360 or newer is used
  for it.
- **`pg_dump`, `pg_restore` and `psql` 16 come from PostgreSQL's own apt repository**, since Ubuntu 26.04
  packages only PostgreSQL 18's client and a restore needs the server's major version. The repository's
  key is checked against its full fingerprint during the build and trusted for that repository alone.
- **A film's black bars stay cropped in more places.** The browser's own picture-in-picture window and
  Safari's video full screen on an iPhone draw the bare video, bars included, whatever the page does.
  - A stream that is converted anyway now has the bars cropped out of it as it is encoded, so it holds
    only the film wherever it is shown, picture-in-picture and every full screen included. The player
    is told not to crop it again. The picture comes out at the scale its whole frame would have had, so
    a crop only ever takes pixels away. A burned-in picture subtitle still keeps the frame whole, since it
    may sit in the bar. So does a hardware conversion whose frames stay on the GPU, whose scaler does
    not crop; the player crops those as before. The plan says which it was.
  - In Chrome and Edge, a film played as it is, or repackaged, goes to picture-in-picture with its crop:
    the picture itself moves into a picture-in-picture window and keeps playing, with a play button and
    a way back.
  - On an iPhone, full screen for a cropped film fills the whole window, under the notch, instead of
    handing the bare video to Safari. Escape, F and the button leave it. A film with nothing to crop
    still uses Safari's own full screen.
- **A film played before its bars were looked at can be cropped during that session.** Starting it puts
  it at the front of the queue. When it plays as it is, or repackaged, the player asks again every few
  seconds for up to three minutes and crops once the bars are found; a repackaged stream no longer holds
  the search back, since it only copies the video. A stream converted when the session opens is shown
  whole for that session: its own conversion keeps the search waiting, so the player is not told to
  wait. The next time it plays, the crop is in the stream.

### Fixed

- **A file of yours is no longer taken for an imported one.** A file written over an imported one, or put in its place
  while an import was interrupted, could be sent to the recycle folder by an upgrade, or deleted with its title. Each
  import now writes down what it lands, and only that is ever set aside or deleted. What stays for lack of proof is
  listed under Console → Library folders, and the activity log says so.
- **Nothing is written to a library whose disk is not there**, also when no title is left in it. Imports wait, say so,
  and land once when the disk is back. A folder that is the library from now on is confirmed in Console → Library
  folders.
- **A replaced file stays in the recycle folder for as long as you set.** One that was set aside by an import that had
  waited for days counted as that old, and the next clean-up could take it.
- **An upgrade that is cut short no longer leaves the title without a file.** If the server stopped after the older file
  was set aside and the better one never landed, the older one stayed in the recycle folder. It is now put back.
- A file you take out of the recycle folder is yours, also when it had been renamed before it was set aside.
- **When two versions of a title finish within seconds of each other**, the one that landed last plays and the older one
  goes to the recycle folder, whichever the library hears of first.
- A film that had lost its file and was downloaded again plays after a restart that interrupted the import, instead of
  saying *File missing* until the next scan.
- The folders for downloads, converted video, prepared copies and backups are not written to while they are inside a
  folder you adopted, and *Needs attention* says which. The same server folder mounted twice is recognised when you add
  it as a library folder.
- The start no longer creates a missing downloads folder while downloads are in progress in it: they wait for its disk.
- **With your own qBittorrent, a torrent you added is never taken over or removed.** Cinomni takes only one that saves
  into the folder it made for that download. Removing a title or a download no longer deletes by torrent hash alone:
  if the torrent now saves elsewhere, or another download uses it, it stays and the history says why.
- **A downloaded subtitle no longer overwrites one you keep beside a video.** A text subtitle under the usual name
  (`Film (2020).en.srt`) now counts for its language: it plays, no provider is asked, and it is never changed. A
  synchronized copy that somebody edited is not deleted either.
- **Two installations that write to one backup folder no longer remove each other's backups.** The number to keep covers
  the backups this installation made. Others stay, are listed, and are yours to delete.
- **A backup is no longer written to the system disk when the backup drive is not mounted.** It is refused, shown on the
  backup card and tried again.
- Stopping the server while a browser is open no longer waits out the full shutdown timeout and then gets
  killed: the live-update stream of each open page now ends when the application is stopping.
- **The torrent sidecar stops when it is asked to.** Every stop, restart and upgrade waited 30 seconds for it and
  then killed it; it now ends in a few seconds at most.
- **A library that was moved keeps playing.** Titles were played from the full path they were first registered
  with, so moving the library together with `Import:LibraryRoot` kept every title and could play none. The scan that
  follows the change corrects the paths once nothing is left at the old place; versions, subtitles and everybody's
  progress stay as they were. [Moving the library](docs/administration/import-and-storage.md#move-the-library) has the steps.
- **A classification region without a list of age ratings is refused.** One such as `ZZ` was stored, and every
  content ceiling then stopped applying without a word. A value that is stored already still starts and is listed
  under *Needs attention*.
- An address that does not exist says so and offers ways on, instead of opening Home without a word. A member who
  follows a link to an administration page reads that it is for administrators only, whether it exists or not.
- A link to one section of Settings opens at that section instead of at the top of the page.
- The title page names languages in English like the rest of the interface, and not in the browser's language.
- The title actions menu no longer runs past the right edge of a phone-sized screen.
- After a member changes their own password, Your account stops listing the sessions that ended with it.
- A dialog whose first field takes focus as it opens (Add user, the library folder dialogs, and others) now gives
  focus back to the button that opened it when it closes, instead of dropping it on the page.
- A search for a title while the metadata provider is down now says which provider did not answer (and that
  nothing was changed) instead of reading as "no results". A provider that stays quiet while another answers
  does not turn the answer into a failure.
- A dialog opened from inside another (discarding an import, calling off an attempt) is the only one that
  answers Escape and Tab; Escape used to close the one underneath as well.
- When the server does not answer, a page says so and that it reads again by itself, instead of showing the
  browser's own error; a library folder that is still being read no longer says it has no files.
- The title page names the languages of every audio track of a file, not only of the main one.
- Imports lists its state and what happens next without scrolling the table sideways, Wanted names the
  series an episode belongs to, and an indexer that failed a search is described in words rather than by its
  code.
- **A release attaches what the installation guide uses.** `init-env.sh` and
  `docker-compose.playback-only.yml` are now release files, and the script runs beside the compose files
  of a folder that is not a clone, reading `env.example` as the release names it. Several guides were also
  corrected where they disagreed with the product (the three variables a first start needs, going back
  after an upgrade, the secret key two-step sign-in needs, the storage floor, the recycle folder).
- **A video that is only repackaged starts at its beginning, and resumes at once.** A film the browser
  cannot open as it is, but whose picture it can play, is copied into a stream while it is watched. That
  stream has no end while it grows, so the player took it for a live broadcast and joined it near its last
  part: minutes in on a fast disk, **Start from the beginning** included. And resuming part way through
  first played the opening of the film, until everything before the place had been copied; leaving in the
  meantime saved the opening as your place. The stream now says where it starts, begins next to the place
  you left off, and nothing is played or recorded before it is reached. Seeking a long way works the same.
- **AV1, VP9, FLAC, Opus and Vorbis in an MKV play with their picture and their sound.** Cinomni asked the
  browser which codecs it plays and repackaged the file into a stream that could not carry them: AV1 and
  VP9 had no picture or did not start, and H.264 with FLAC, Opus or Vorbis was silent. The stream is now
  one that carries the picture, and sound it cannot carry is converted.
- **A recording (`.ts`, `.m2ts`, `.mpg`, `.vob`) starts at the place you left it or jumped to.** Such a file has no
  index, so a jump showed one still or broken picture for up to ten seconds under a sound that went on, and a film
  that is only repackaged always began at its beginning.
- **A film that is repackaged or converted no longer stands still a few seconds after it starts.** It was handed to
  the player with a single piece of video, and the player asked for more just as that ran out: with keyframes far
  apart, or a busy server, the picture waited for the answer. It is now handed over with enough to play until then, or
  two seconds later at most, so a conversion can take a moment longer to start.
- **Picture subtitles land where they belong whatever the size of the picture.** A disc's are drawn for 1920x1080.
  Over a 720p film they fell outside the picture and never showed, and over a 4K one they were drawn small in its
  top left quarter. They are now fitted to the frame.
- **A player that dies gives its stream back, and you can end one of your own from another device.** A browser that
  crashed or a device switched off kept its conversion for five minutes, whoever was waiting for it. One that was in
  sight now gives it up after a minute to whoever needs it, and after two in any case; a player in the background or
  paused is left alone. *No stream is free right now* lists your own streams, with **End and play here**.
- Changing the quality, the sound track or the place while all your streams are in use is no longer refused because of
  the stream it replaces, leaving while one was starting no longer keeps its place taken, and a paused film whose
  stream ended no longer starts again by itself.
- **In Firefox, choosing a subtitle, a sound track or a quality no longer opens a floating window instead.** Firefox has
  a picture-in-picture button of its own over every video, and took clicks meant for the settings that lay over it.
- **A film wider than 16:9 counts as the quality it was made in.** A 1080p film stored without its black bars
  (1920x800) was judged by its height and counted as 720p, so each search for something better could take the same
  release again. Files already in the library count right without being scanned or imported again, and one that turns
  out to be good enough is no longer searched for every week.
- **A release is not downloaded again for being better than itself.** One whose name promises more than its picture
  has, such as a 1080p that is really 720p, looked better than the file it had left, and was downloaded and imported
  again each time something better was looked for. A release that was imported before is now judged by the file it
  left: it is passed over while that file is no better than the one there now, and the search says why. The same
  release from another indexer is recognised by its exact name. You can still choose any release by hand.
- **Only what landed counts as imported.** When a title arrived another way while its own release was waiting to be
  imported, that release was recorded as imported. It now says that the title arrived another way.
- **Adding a title that is already there changes nothing.** A search page left open went on offering **Add** for a
  title added since from elsewhere, and using it set what is monitored back to everything. It now says the title
  is in the library and links to it. Two people adding the same title at the same moment both get it, instead of
  a server error for the slower one. A title that was just removed can be added again without reloading the page.
- **Choosing what to watch of a series just added no longer fails while its seasons arrive.** The two wrote the same
  rows at once and one of them could be refused, with the choice half made.
- A search with a character the database has no place for finds nothing, instead of answering with a server error.
- **Sound the browser cannot play no longer costs a conversion of the picture.** H.264 with Dolby or DTS
  sound, the most common film file there is, was converted whole on the server's processor, with the
  picture losing quality and a 4K one held to 1080 lines. Only the sound is converted now; the player
  says **Remux** and why.
- **Correcting a file that is already in the library no longer takes it out of it.** The file was taken for
  a copy of itself while the library let go of its old record.
- **A title removed together with its files takes only what Cinomni imported for it.** A file of your own put in the
  place of an imported one, under the same name, was deleted as well. Each file is now looked at when it is about to
  be deleted. It stays when you put it there, wrote it over the imported one, left it out or gave it to another title.
  Copies that an earlier upgrade left elsewhere in the library go too, also after the library was moved. A file that
  cannot be deleted at the moment is tried again, and listed under *Needs attention* if it never can.
- **An episode says so when it is left without a file.** When a file with two episodes was replaced by a better one of
  only the first, the second went on as available with nothing to play. One left like that by an earlier version is put
  right at the first start. It is not searched for by itself.
- **An upgrade moves the imported file it replaces to `library/.recycle` whatever the two are called.** With film files
  named after their release, which is the default, the old one stayed in the library for ever. Files you adopted or
  placed by hand stay where they are, and so does one that holds an episode nothing else has, or that you moved back
  out of the recycle folder.
- **Renaming files and folders of the library no longer gets in the way of an upgrade.** A scan could play the older
  version again because it had another name by then; episodes in a series folder you had renamed stayed beside the
  better ones; a better file of two episodes could not be imported after the library had been moved; and a title
  upgraded in between could not be played after moving the library once more.
- **An import never takes the place of a file that plays something else.** Once you had said that a file is another
  episode than its name says, the next download of the episode in the name moved it to the recycle folder. It now
  lands beside it.
- **A title could wait for ever for something that was not going to happen.** A download whose record was
  gone, an import that was left for an administrator, or a queued task that had run out of tries kept its
  title in *Downloading* or *Importing* with nothing left to move it. Cinomni now looks once a minute and
  moves such a title on, with the reason. A transfer the engine lost and cannot take back ends too, after the
  stall timeout.
- **A file that is not a video no longer enters the library as a title that cannot be played.** When ffprobe
  finds no picture in it, or no length, the release is refused and the title looks for another one.
- **The same film or episode is no longer imported twice.** An import that finishes after its title was met by
  another release, given up or removed is not carried out, and a file whose content is already in the
  library is not added again.
- **A finished download is no longer written off while its disk is away**, and one that has finished no longer
  shows the speed it had at the last moment.
- **Seeding survives an upgrade.** Recreating the sidecar, which every upgrade does, cleared the
  torrents it held, and Cinomni closed each finished download as `SeedingLost`, so an upgrade ended all
  seeding. A finished download now goes back to seeding from its last checkpoint once egress verifies,
  but only seed-only: the sidecar adds it in libtorrent's upload mode and outside its queue, so it never
  requests a piece, and nothing deleted from staging since it finished is fetched again. It goes back
  only when every file it wanted is still in its folder at its size; otherwise, or if the engine's
  check finds it incomplete, it is closed as before with the reason on its history, files kept. The
  seeding limits keep counting from the checkpoint. The sidecar image and the application image must
  both be this version.
- **A download held while the VPN tunnel was down could stay paused for ever after the tunnel came
  back.** Releasing it writes a line on its history, numbered after the last line read. Those lines were
  not always read in order, so the number could be one already taken. The save then failed on every
  check. The download stayed held, a manual resume was refused under the default policy, and Cinomni
  went on reporting the tunnel as verified. Two downloads held at once were enough. The next number is
  now one past the highest, so the release lands and the download carries on from where it stopped. An
  acquisition and an import number their history the same way and had the same weakness, so a change
  to either could fail the same way and not be saved. They are fixed too.

## [0.1.0-alpha.5] - 2026-12-10

**Usenet for a release that is already a video, Quick Sync on Intel, a film's IMDb id, and a picture
that fills the window.** A Newznab release that is a single video file downloads over NNTP. Quick Sync
works on an Intel GPU, and the first run on real GPUs is recorded. A film now gets the IMDb id its
metadata carries, "Refresh metadata" fetches when you press it, and an indexer definition can send the
year. The player gives a playing film the whole window and crops black bars a file carries inside its
picture. Still an alpha: read *Versioning* for what that promises.

**Upgrade notes:**

- A film added before this version has only its TMDB id, and films are never refreshed on their own.
  Press *Refresh metadata* on it once to give it its IMDb id, which an indexer that searches by IMDb id
  and OpenSubtitles both use.
- On the first start, Playback looks for black bars in every file already in the library: one file at
  a time, in the background, never while a conversion runs. A 4K file takes a few seconds of CPU.

**Known gaps in this alpha:**

- The VPN drop drill has not been run on a real tunnel. An Intel Arc A380 and an NVIDIA GeForce RTX
  2070 passed their hardware tests (DEPLOYMENT.md section 9); that is not a substitute for the drill
  in DEPLOYMENT.md on your own installation.
- A 4K HDR source that has to be converted on the CPU still does not play at the default limits. It
  stops after a minute and says which setting to change.
- Dolby Vision profile 5 is not given the HDR10 curve, and this image still cannot interpret that
  colour. A conversion does not claim the colours are fixed.
- Usenet downloads only an NZB that is already a video file. A packed release (rar or par2) is
  refused; nothing is repaired or unpacked.
- Black bars are not cropped in picture-in-picture or in iOS Safari's own full screen, and a file plays
  whole until it has been looked at.

### Added

- **A Usenet release that is already a video file can be downloaded.** A Newznab release is no longer
  handed to the torrent engine. With `Downloads__Usenet__Host` set, its NZB is fetched and the articles
  are downloaded over NNTP into the staging folder. The password stays in configuration and is not
  logged. Usenet leaves over this machine's own connection; it is not the torrent tunnel. A packed
  release (rar or par2) is refused and not downloaded: unpacking and repair are not built, and Import
  does not accept an archive. No server configured, the release fails with that reason instead of
  being fetched as a torrent, and its NZB is not taken from the indexer. A server that stops answering is waited out for 15 minutes before the
  download fails, no call to it can wait for ever or read more than a part may hold, and the working
  files are removed once the download finishes or fails.
- **DEPLOYMENT.md section 9 records the first run on real GPUs.** An Intel Arc A380 passed VAAPI and
  QSV, and an NVIDIA GeForce RTX 2070 passed NVENC: each encoded H.264 and HEVC and decoded both. The
  section also says what Docker inside an unprivileged LXC container needs before NVENC can work.
- **A film that carries black bars inside its picture is cropped to fit the window.** Some files hold a
  wide film (2.39:1, say) inside a 16:9 frame, with the bars part of the picture. In a window of any other
  shape the player then showed black on all four sides. Playback now finds the picture inside the bars
  once per file, with FFmpeg's `cropdetect` on a few keyframes spread through the film, and the player
  crops to it, so the film fills the window's width and only its own shape leaves black above and below.
  It only crops a plain bar: the same band at both edges, at least 2% of the frame, leaving a shape a
  film can have, across most samples; anything less certain is shown whole. A file is looked at after
  it is imported, and on the first start the files already in the library are queued once. The work
  runs in the background, one file at a time, and waits while any conversion runs; a 4K file takes a
  few seconds of CPU. A stream that burns a picture subtitle in is not cropped, since the subtitle may sit
  in the bar. A new `playback.picture_areas` table holds the results.
- **An indexer definition can send the year.** A search URL template may use `{{year}}` beside
  `{{term}}` and `{{category}}`. Until now a definition could only send the title, so a general site
  asked for "Arrival" returned every release with that word in it. The year is substituted where the
  template puts it and is never added to the term on its own; with no year known it substitutes
  nothing. A template that puts it where it would decide the host (in the address, or as
  `/{{year}}/search`, which becomes `//search` without one) is refused when it is uploaded. Definitions
  you already have keep parsing as they did. A manual search with an empty term is no longer sent to a
  definition-backed site: it asked the site for nothing, and next to an unknown year it could do the same.

### Fixed

- **Quick Sync (QSV) works on an Intel GPU.** The `-hwaccel` image had Intel's VAAPI driver and the
  oneVPL dispatcher, but no runtime behind them, so every QSV test failed with `Error creating a MFX
  session: -9` and QSV was never used. The image now installs `libmfx-gen1.2`. Tiger Lake and newer
  only: an older Intel GPU still fails the QSV test and uses VAAPI, as it did before. Pull the new
  `-hwaccel` image; nothing else changes.
- **A movie knows its IMDb id.** TMDB publishes a film's IMDb id, and Cinomni read it only for a
  series; and no metadata refresh ever copied a provider's ids onto the title. A movie added from a
  search therefore only ever had its TMDB id: a Torznab indexer that searches by IMDb id was asked by
  title alone, and OpenSubtitles could not match the film by it. A refresh now gives the title the
  IMDb, TMDB and TheTVDB ids its metadata carries, when it has none from that provider yet. An id the
  title already has is never replaced, one another title holds is left with it, and a value that is
  not shaped like that provider's ids is not stored. A title you already have gets them the next time
  its metadata is refreshed.
- **A definition search for a kind spelt in another case keeps its category.** The request was
  chosen ignoring case, but `{{category}}` was looked up with the exact spelling, so a manual search
  for `movie` sent no category where one for `Movie` sent the request's own. Monitoring always uses the
  exact spelling, so automatic searches were not affected.
- **A playing film has the whole window.** The player's title bar and the source-code line each took a
  strip of the window's height, so the picture was shorter than the window, narrower with it, and
  framed in black on every side. Both now lie over the picture and fade with the controls, and they
  come along when the player goes full screen. A 16:9 film fills a 16:9 screen; a wider one has black
  only above and below, which is where a file that carries its own bars keeps them.
- **"Refresh metadata" fetches when you press it.** The button queued the same refresh the scheduler
  does, and the seven-day refresh window applied to it: for a week after a title was added it answered
  "queued" and fetched nothing, so a correction at the provider (or an id Cinomni had learnt to read,
  like a film's IMDb id) never reached the title. A refresh you ask for now runs within that window and
  within the wait after a failed fetch. It still never runs beside a refresh of the same title already
  under way, and scheduled refreshes keep their pace.

## [0.1.0-alpha.4] - 2026-10-28

**A tunnel that is actually up, a title you can place, and profile 5 no longer painted the wrong colour.**
A healthy WireGuard tunnel is accepted. A film is downloaded only when the release is that film. You
can move a title onto a shelf from the console, and release the pin. Dolby Vision profile 5 is no
longer given the HDR10 curve. Still an alpha: read *Versioning* for what that promises.

**Known gaps in this alpha:**

- A 4K HDR source that has to be converted on the CPU still does not play at the default limits. It
  stops after a minute and says which setting to change.
- The VPN drop drill has not been run. One Intel Arc A380 passed the startup hardware test (VAAPI
  H.264 encode, HEVC encode, and decode). That is not a substitute for the drill in DEPLOYMENT.md on
  your own installation.
- Dolby Vision profile 5 is not given the HDR10 curve, and this image still cannot interpret that
  colour. A conversion does not claim the colours are fixed.

### Added

- **A WireGuard peer you bring yourself.** `VPN_SERVICE_PROVIDER=custom` now forwards
  `WIREGUARD_PUBLIC_KEY`, `WIREGUARD_ENDPOINT_IP` and `WIREGUARD_ENDPOINT_PORT` from `.env`. The
  endpoint must be an IP. Leave them empty for a provider on gluetun's list. The private key stays
  in `.env` and is not a setting.
- **Move one title, or release its pin, from the console.** Console → Collections → Place a title
  searches the library (or lists the titles already pinned), moves a title onto a shelf — which pins
  it, so rules leave it there — and releases a pin so the rules place it again. The confirmation
  warns when the move would let more people see the title, or hide it from people who can see it now.
  Until now both actions existed only as API calls.

### Fixed

- **A healthy WireGuard tunnel is no longer refused.** The kill-switch read only the main routing
  table. A WireGuard tunnel leaves that default on the underlay so its own handshake can still
  leave, and installs the route ordinary packets use in another table. Gluetun does this. The
  sidecar reported `default-route-not-via-tunnel` and, under `block`, refused to start. The check
  is now the kernel's own lookup, the one `ip route get` performs. A missing device, a lookup that
  cannot be taken, a reply for a different address, and a household source address are still not
  healthy.
- **Dolby Vision profile 5 is no longer tone-mapped with the HDR10 curve.** That curve treats the
  picture as PQ in a standard colour space, which is what painted a profile 5 file green or purple:
  profile 5 has no HDR10 base layer, and this image's FFmpeg cannot interpret its colour. A conversion
  of a file whose profile was read as 5 does not apply the curve, and the plan says so. Profiles 7 and
  8 still tone-map from their HDR10 base layer. A Dolby Vision file whose profile could not be read is
  still tone-mapped as HDR10.
- **A film is downloaded only when the release is that film.** A film's releases were judged on
  quality, size and format alone. An indexer that searches by text answers with anything carrying the
  words, so a search for "Teddy" (2021) accepted a 2160p Teddy Swims concert, which was downloaded and
  filed as the film, and series episodes with "Teddy" in their titles. A film release now needs the
  catalog's title and, when it states a year, the catalog's year exactly: the same search offered the
  French "Teddy" (2020) for the Tamil one. A release numbered as an episode is never a film. Each
  rejection shows what was compared. A film whose releases use another name, such as its
  original-language title, or another year, is now rejected; **Download anyway** still takes it by
  hand. Files already in the library are not checked again.

### Upgrade notes

Take a backup first, as for any upgrade. Nothing else needs doing by hand: the migrations run on start.

- `docker compose pull && docker compose up -d` is what picks up the new sidecar. The published
  `0.1.0-alpha.3` sidecar still refuses a policy-routed WireGuard tunnel.
- If `.env` sets `CINOMNI_IMAGE_TAG`, change it to `0.1.0-alpha.4` before that pull. Unset, Compose
  uses the default in `docker-compose.yml`, which this release moves.

## [0.1.0-alpha.3] - 2026-10-21

**Your own password, subtitles that fit, and a straight answer when a video is too heavy.** An account
can change its password. Subtitles now download from OpenSubtitles, are checked to be for your title,
and are re-timed against the audio. A conversion the server cannot keep up with stops and says what to
change, instead of buffering. Still an alpha: read *Versioning* for what that promises.

**Known gaps in this alpha:**

- A 4K HDR source that has to be converted on the CPU still does not play at the default limits. It now
  stops after a minute and says which setting to change (see *Changed*).
- No real GPU and no real VPN tunnel drop have been tested (see *Accepted risks* in ROADMAP.md).
- Dolby Vision profile 5 tone-maps with wrong colours.
- Moving a single title to a collection by hand, or releasing its pin, has no console screen yet (the
  API has both).

### Added

- **Change your own password.** Your account → Password asks for the current password and the new one
  twice. Changing it signs out every other device signed in to that account; the one you used stays
  signed in. Until now only the database procedure in DEPLOYMENT.md could change a password.
- **Downloaded subtitles are checked against the audio and re-timed when they are off.** A SubRip
  or WebVTT subtitle is playable as soon as it lands; in the background, Cinomni then listens to
  four-minute stretches at the start, middle and end of the video, works out how far the subtitle
  is ahead or behind (up to a minute either way), and also detects a subtitle made for a 25 fps
  release playing on a 23.976 fps one, or the reverse. When the start, middle and end agree and the
  match is clear, it writes a corrected copy beside the original (`<name>.<lang>.synced-<code>.srt`) and
  plays that. Otherwise it keeps the original and says why. The downloaded file is never changed.
  On a title's page, under **Subtitles**, each subtitle shows the result ("Synced +1.24 s",
  "Original kept: low confidence", and so on) with the reason. Administrators can **Re-sync** or
  **Revert** to the downloaded file there. ASS subtitles and forced subtitles are not re-timed, and
  subtitles you already have are not re-checked until you ask. It runs one subtitle at a time on its
  own worker, so imports and downloads do not wait for it. It uses the FFmpeg configured for playback
  (`Playback__Ffmpeg__BinaryPath`). If FFmpeg is missing or too slow, the subtitle stays as downloaded.
  Set `Subtitles__Sync__Enabled=false` to turn it off.

### Changed

- **A video too heavy for the server now says so instead of buffering for ever.** A conversion that
  stays slower than the video plays for a whole minute is ended, and the player says why and what an
  administrator can change: the resolution settings, a hardware encoder, or `CINOMNI_CPUS`. A conversion
  the system kills for running out of memory says so too, naming `CINOMNI_MEMORY`.
- **Conversions on the CPU are held to 1080p by default.** A new setting, Console → Settings → Playback →
  *Software encoder maximum resolution*, brings taller video down when no hardware encoder is used; set it
  to `original` for the previous behaviour. A hardware encoder is not affected.
- **Slow starts no longer fail.** Starting a conversion waits up to 20 seconds for its first segment,
  instead of 5, before handing the stream to the player, so a heavy source no longer fails on a
  playlist that did not exist yet.

### Fixed

- **Subtitles are downloaded from OpenSubtitles at all.** Every search failed against the real API:
  it answers anything but its own spelling of the search address with a redirect, which Cinomni does
  not follow, and refuses a download that does not ask for JSON. Both are fixed.
- **The subtitle chosen is the one for your title.** A candidate used to be scored only by its rating
  on the provider, which is 0 for most files, so nothing was accepted. With the threshold lowered,
  the first file returned won, and that was sometimes another film that only shared a word with the
  release name. A candidate now has to match the title it is for: the same IMDb id, or the same title
  and year for a film, and the same series and episode number for an episode. A subtitle for anything
  else scores 0. Among the ones that match, the same release group, source and resolution as your
  video ranks first, then downloads and trusted uploaders, and a machine translation ranks last. Films
  are searched by IMDb id, or by title and year, instead of by release name. Each candidate keeps the
  reason for its score. `Subtitles__MinScore` now defaults to 40, which requires a matched identity.
- **A title that already carries a subtitle in your language is not searched again.** The preference
  names a language in two letters (`en`) and a video's own tracks are tagged in three (`eng`). Compared
  literally they never matched, so every title was searched for a subtitle it already had, and the
  download landed beside it. Only a text subtitle counts. A Blu-ray remux often carries a language only
  as pictures (PGS or VobSub), which the player can show only by burning them into the video. That is a
  full conversion, too slow for a 4K file on most servers. For such a language Cinomni downloads a text
  subtitle, which plays without converting anything.
- **A subtitle in the wrong alphabet is passed over.** A file labelled English but written in Hebrew
  was downloaded as the English subtitle. A download is now checked against the alphabet of its
  language, and up to three candidates are tried in order before the search waits for its next
  attempt.
- **A converted title is no longer marked watched early.** When the server had no runtime for a file,
  the player reported the length of the converted stream so far as the film's length; catching up with
  a slow conversion then marked the title watched a minute in, and the next play started from that wrong
  length. The runtime now comes only from the server, or from the browser when it plays the file
  directly; a converted stream with no known runtime records the position without marking anything.
- **The logs no longer grow without bound.** The application wrote the SQL of every database command
  at `Information`, about 8 MB an hour on an idle installation, into a Docker log file nothing
  rotated. It now leaves those out, and every service in `docker-compose.yml` and the VPN overlay
  keeps at most three 10 MB log files. Recreate the containers (`docker compose up -d`) for the
  rotation to apply; the logs already written stay until then.

### Upgrade notes

Take a backup first, as for any upgrade. Nothing needs doing by hand: the migrations run on start.

- `docker compose pull && docker compose up -d` recreates the containers, which is also what turns
  the log rotation on.
- `Subtitles__MinScore` now defaults to 40. If you set it yourself, a value under 40 accepts a
  subtitle whose title could not be confirmed.
- With SubDL configured, earlier versions could download a second subtitle for a language the video
  already carried, and sometimes one for another title. Those files stay beside the video
  (`<name>.<lang>.srt`); delete them by hand if you do not want them.

## [0.1.0-alpha.2] - 2026-09-26

**Collections that fill themselves.** Titles can now be placed on collections by rules instead of
only by hand, and because a collection decides who can see a title, every change is previewed
before it is saved. Still an alpha: read *Versioning* for what that promises.

**Known gaps in this alpha:** the four listed under 0.1.0-alpha.1 still apply, and moving a single
title to a collection by hand, or releasing its pin, has no console screen yet (the API has both).

### Added

- **Rule-based collections.** In Console → Collections, a collection can carry rules on
  kind, genre, age rating, year, runtime, original language or title, and the collections are asked in
  an order you set: the first rule that matches decides which shelf a title sits on, and therefore who
  can see it. Every rule or order change can be previewed first, and the preview lists what would
  move, including titles that would fall back to the open default collection. Titles are placed when
  they are added and again when their metadata arrives. Saving is only possible after a preview, and
  it warns when titles would leave a restricted collection for an open one.
- **New titles wait for their metadata while rules exist.** A title added while any collection rule
  exists is hidden from members until its metadata arrives, because until then the rules cannot see
  its genres or age rating and it would otherwise sit on the open default collection. Administrators
  see it with a notice; placing it by hand (through the API for now) also releases it. Titles added without a provider id are
  not held, since nothing would ever release them.

### Changed

- **Moving a title to a collection by hand now pins it there.** Rules leave a pinned title alone until
  the pin is released.

### Upgrade notes

Take a backup first, as for any upgrade. Nothing needs doing by hand: the migrations run on start.

- Titles that already sit outside the default collection are pinned by the upgrade, so saving the
  first rule cannot move them and nobody gains or loses sight of anything. Existing collections are
  asked in the order they were created.

## [0.1.0-alpha.1] - 2026-09-26

**The first public version, and an alpha.** Everything the project has built so far, released for
people who run it knowingly: the movie and series flow works end to end and survives restarts, but
capabilities are still landing, there is no upgrade history yet, and the known gaps below are real.
Read *Versioning* for what an alpha does and does not promise.

**Known gaps in this alpha:**

- An account cannot change its password; recovering one needs the SQL in DEPLOYMENT.md.
- Transcoding a 4K HDR source on the CPU needs more than the default `CINOMNI_CPUS=4.0` /
  `CINOMNI_MEMORY=2g`; with the defaults, FFmpeg runs out of memory and playback stops.
- No real GPU and no real VPN tunnel drop have been tested (see *Accepted risks* in ROADMAP.md).
- Dolby Vision profile 5 tone-maps with wrong colours.

### Added

- **A player with real choices.** The web player has its own controls (seek bar showing what is
  buffered and how far a conversion has got, ±10 s, volume, speed, full screen, picture in picture)
  and keyboard shortcuts. Viewers pick the audio track, the subtitles and a quality (1080p/720p/480p/
  360p with a bitrate cap); audio and quality open a new stream from where they are, subtitles switch
  in place. The tracks chosen are remembered per title.
- **Subtitles in the browser.** Text subtitles inside the file and the ones Cinomni fetched (SubRip,
  ASS, WebVTT) are served as WebVTT and drawn by the player; an unmarked SubRip in Windows-1252 shows
  its accents. Picture subtitles (PGS, VobSub) can be burned into the video, which always converts.
- **Transcoding settings in the console.** Console → Settings → Playback now holds the preferred
  hardware backend, hardware decoding, the output codec (H.264, or HEVC when the device plays it and
  the GPU encodes it), encoder speed and quality, a server-wide resolution and bitrate ceiling,
  software threads, HDR tone mapping and its curve, audio channels and bitrate, and picture-subtitle
  burn-in. Every key can also be pinned by environment variable (`Playback__Transcoding__*`).
- **Hardware that is tested, not assumed.** Each backend is tried with a real encode and decode at
  startup (VAAPI, Quick Sync and NVENC on Linux, plus AMF on a host running natively on Windows), and
  only what passes is used. The console shows every test and its failure, and **Run hardware test**
  repeats it without a restart.
- **HDR and Dolby Vision to SDR.** A transcoded HDR10, HLG or Dolby Vision source is tone-mapped so it
  no longer looks washed out; decode stays on the GPU where there is one. Dolby Vision profile 5 may
  still show wrong colours.
- **A conversion starts where you are.** Resuming or seeking far into a transcoded film starts the
  conversion there instead of waiting for it to catch up. The full timeline comes from the runtime
  and bitrate Import now records for each file (migration `AddVersionRuntime`, applied at startup);
  a file imported earlier gets its runtime from the first time it is played.

- **A content ceiling, per account and off by default.** An administrator can hide titles above a
  classification for one account. Unrated titles stay visible. Only US, ES, DE and GB have a ladder;
  any other region cannot have a ceiling set. A ceiling does not survive a region change: it stops
  applying, and the account page says so, rather than enforcing the old certificate under the new
  rules. Administrators are not filtered.

- **Declarative indexer login.** A definition that declares a `session.login` block now signs in with
  the indexer's stored credential, keeps the session, and notices when the site expires it. The
  indexer listing reports whether a login is declared, whether a session is held, and when it was
  captured; testing an indexer reports whether the test searched authenticated.
- **A build identity.** `GET /api/system/info` reports the version, the commit and the build date, and
  the web client shows them. A build that was not stamped says so rather than guessing (see
  *Which build am I running?* in [DEPLOYMENT.md](./DEPLOYMENT.md)).
- **Indexer catalog sources.** Cinomni ships no list of sites. The catalog in the console is empty
  until you add a catalog source: a name and an https URL you choose, publishing a JSON manifest of
  indexer definitions in Cinomni's own format ([docs/indexer-catalog-format.md](./docs/indexer-catalog-format.md)).
  Cinomni fetches it when you add it and whenever you press *Refresh*, keeps the last valid manifest so
  the catalog survives a restart or the source being down, and shows why a refresh failed. A manifest
  with any invalid entry (including one that declares a login) is rejected whole and the previous one
  kept. Two sources may offer the same key; each installs its own indexer.
- **Published images and releases.** Every image is published to GitHub Container Registry
  (`ghcr.io/cinomni/cinomni`, its `-hwaccel` variant, and the three sidecar images), stamped with the
  version, the commit and the build date, and `docker-compose.yml` pulls them. `CINOMNI_IMAGE_TAG` in
  `.env` chooses the version; `docker-compose.build.yml` builds from source instead.
- **Per-indexer credentials.** Encrypted at rest under `CINOMNI_SECRET_KEY`, write-only over HTTP.
  Torznab indexers finally send their API key, which they never did before.
- **Hardware transcoding** on VAAPI, NVENC and QSV, behind two opt-in Compose overlays. Never run
  against a real GPU; see *Accepted risks* in [ROADMAP.md](./ROADMAP.md).
- **An operator console** at `/console`, and a settings store that changes eleven keys without a
  restart.
- **A throttle on the anonymous credential routes.** Login and first-run setup are rate-limited per
  client address, answering 429 with a `Retry-After`; the permits and the window are settings an
  operator changes without a restart. IPv6 clients are counted by /64 prefix, and a shared
  concurrency backstop bounds simultaneous password verifications however many addresses appear.
  Publishing beyond loopback needs `CINOMNI_TRUSTED_PROXIES` **and** a proxy that writes
  `X-Forwarded-For` itself (see [DEPLOYMENT.md](./DEPLOYMENT.md)).

- **Two-factor authentication (TOTP), per account and opt-in.** Enroll from your own account with a
  QR code or the secret, confirm with a code, and keep the ten single-use recovery codes it shows
  once. Signing in becomes two steps: the password returns a short-lived challenge, and a code
  answers it. Turning it off needs the password and a current code, and ends every other session.
  Recovery codes work even if `CINOMNI_SECRET_KEY` is lost, and DEPLOYMENT.md documents the way back
  when those are gone too.
- **A content security policy, and the hardening headers around it**, on every response the Host
  serves. `script-src 'self'` with no `unsafe-inline` or `unsafe-eval` is what protects the session
  token the client keeps in `localStorage`; `Referrer-Policy: no-referrer` stops the metadata
  provider's image host from being told which page a viewer is on. HSTS is sent only over TLS, which
  for this image means only behind a proxy that forwards the scheme.

- **A cap on how many requests one account may have open at once.** Off by default, so nothing
  changes until an administrator sets it; a per-account limit overrides the installation default in
  either direction, and zero lifts the cap. Open means pending or approved-and-not-yet-playable; a
  rejected request and a fulfilled one both give the slot back, so the limit is on how much of the
  approval queue one person occupies rather than on how much they may ask for over a lifetime. The
  refusal names the numbers, so the interface can say "you have 5 of 5 open" rather than "no".
  <br>There is deliberately **no download quota**: an acquisition carries no account, because after
  approval the spine runs on monitoring policy rather than on people, and one season pack can satisfy
  what three people asked for. Bounding disk or bandwidth is an installation-level concern and a
  different feature.

### Fixed

- **A transcode no longer tries NVENC on a machine without an NVIDIA GPU.** Detection took FFmpeg's
  encoder list at its word, so every conversion first failed on NVENC and only then fell back to the
  CPU. The NVIDIA overlay also asked for too little of the driver (`compute` is now included); without
  it NVENC could not start at all.
- **A file converted for a smaller screen is now actually scaled down**, and a file with an extra
  audio track the device cannot play (a DTS track beside an AAC one) is no longer converted entirely.

- **The two-step sign-in no longer runs out early on a fast clock.** The code screen counted down
  to the server's expiry time using the browser's clock; a device running ahead of the server sent
  its user back to the password before the request had expired. It now counts the lifetime the
  server gives from when the reply arrived.
- **Disabling an account, or giving up your own administrator role, asks first.** Demoting yourself
  also reloads who you are, so the console closes rather than refusing every click.
- **A setting someone else changed meanwhile reloads** instead of failing on every retry.
- **Failures that used to be silent now say so**: unblocking a release, switching a notification
  channel on or off, granting or revoking access to a collection, and reading who has that access.
- **A title you just added stops offering "Add"** and shows in the library without a reload.
- **Artwork choices have names** a screen reader can announce.
- **Titles from the trending list arrive unwatched.** Turning the list on used to start looking for
  every title on it, up to forty every six hours. They are now catalogued with monitoring off: switch
  on the ones you want from the title's page. When a household member's request for one of them is
  approved, the approval switches it on. A title an approval finds already switched off (by the list,
  or by you) is switched on too. A narrower policy you set is kept. **Titles the list added before
  this change stay monitored**: the console's *Trending* page lists them, if you want to switch them
  off.
- **The trending list no longer stops at the first title that fails**, and a title whose details could
  not be fetched is tried again on the next run rather than left bare.
- **The calendar lists episodes only**, as it always did in practice: Cinomni has no release date for
  a movie to put on it, and the page no longer says it shows movies. A window that runs past the year
  9999 is refused with 400 instead of failing with 500.
- **A release that was blocked when a search found it is recorded as rejected**, so it is cleaned up
  with the other rejections instead of being kept forever as if it had been accepted. Unblocking it
  now says so on its explanation, and grabbing it afterwards neither asks twice nor is recorded as
  overriding the profile. The same goes for a release passed over because it already failed that
  title: it is recorded as rejected, and grabbing it by hand is an override. Blocking and grabbing
  the same release at the same moment no longer fails with 500.
- **A SubDL subtitle is stored in the format it is.** Its format was guessed from pieces of its name,
  so `The.Assassin.srt` was saved as `.ass` and a VobSub `.sub` as `.srt`; it now comes from the
  declared format or extension and is confirmed against the file's own first lines. A `.sub` is
  skipped, since it cannot be served.
- **A metadata provider that answers with malformed JSON backs off** and is reported like any other
  failure, instead of being retried at once.
- **A TheTVDB token the provider stops accepting is replaced at once** (the request signs in again
  and is sent once more) rather than failing every call until its assumed 25-day lifetime ran out.
- **A FlareSolverr challenge gets its full minute.** Cinomni waited 30 seconds for a solve it had also
  allowed 30 seconds, so a slow challenge always failed. A browser request that runs out of time now
  fails that request only, instead of ending the whole search, and an indexer whose detail pages fail
  twice in a row is not asked for the rest.
- **Indexer settings that do not fit are a named 400**, not a 500: a name, base URL, credential
  username or definition name over its length, capability lists over 200 characters or a search
  parameter containing a comma. Setting capabilities answers 400 for such a list; only an unknown
  indexer is a 404.
- **A definition with a CSS selector that cannot compile is refused** when it is uploaded, dry-run or
  installed from the catalog, naming the rule. A definition already stored keeps working as it did.
  `search.pagination` is still accepted but was never followed; a search reads the first page only.
- A negative size or seeder count from an indexer is read as zero, so a minimum-seeders setting still
  refuses it.

- **A download that stops moving fails after a day** and its goal searches for another release; it used
  to sit in Downloading for ever. Paused, network-held and engine-queued downloads are waiting, not
  stalled. The failed torrent leaves the engine, as one the engine failed does. Needs the
  `TrackTransferProgress` migration, applied at startup; `Downloads__Transfers__StallTimeout` changes
  the day.
- **New downloads stop seeding at a ratio of 1.0 or after 7 days**, whichever comes first; they seeded
  without limit. `Downloads__Transfers__SeedRatioLimit` and `SeedTimeLimit` change either bound, and
  `none` lifts it. A download already seeding keeps the rule it had.
- **A finished download the sidecar no longer holds is closed** (`SeedingLost`) instead of showing
  Seeding for good; a sidecar restart ends seeding.
- **Pausing or resuming a finished download is a 409** that changes nothing. It used to pause the
  seeding torrent and then answer 500.
- **Resuming a held download under `pause-and-alert` actually resumes it.** The sidecar's own hold kept
  the torrent still.
- **A release that failed can be tried again** without restarting the sidecar, and the retry writes to
  its own folder.
- **The sidecar rejoins a tunnel that restarted.** It exits once the tunnel device has been missing for
  two minutes so its restart policy starts it in the tunnel's new namespace, and Compose restarts it
  with a tunnel it recreates.
- qBittorrent's queue (`queuedDL`) and its 5.x `stoppedDL`/`stoppedUP` states are read correctly.

- **A body the API cannot use is a 400 in the error envelope**, not a bare 500: a login missing its
  password, JSON that does not parse, a value of the wrong type. An exception no endpoint caught is a
  500 in the envelope too, with fixed text and nothing of the exception.
- **Two administrators can no longer be demoted or disabled at the same moment into none**, and two
  first-run setups sent at once no longer create two administrators.
- **A username longer than 100 characters is refused by name** instead of failing the insert.
- **A role that does not exist (`"role": 7`) and an open-request limit below 0 or above 1,000 are
  refused.** A negative limit used to be stored and read as "no limit"; the `RememberAcceptedTotpStep`
  migration rewrites any stored one to 0, which means the same thing.
- **The web client no longer signs you out when the server is down.** Reloading a tab while the server
  restarted, or behind a proxy that answered with its own error page, threw the session away. Only a
  refused token ends it now; anything else shows "Cinomni can't be reached" with a retry, still
  signed in.
- **Tabs follow a sign-in or sign-out made in another tab.** A tab kept showing the previous account
  and its cached data while its requests carried the new account's token, and a request still in
  flight on the old token could sign the new session straight back out.
- **Changing one permission no longer touches a content ceiling set under another region.** The users
  page sent the ceiling back with every toggle; after a region change that either refused the toggle
  or quietly switched the old restriction back on. An unchanged ceiling is now kept exactly as it was.
- **Imported titles show up without a reload** on the series page, the player and the calendar: the
  live updates were invalidating cache keys no page used.
- **A transcoded stream that dies shows the retry screen** instead of a black player, and Safari (which
  plays HLS itself) can play transcoded sessions at all: its segment requests carried no token and
  were refused. The playlist served to it now hands the same token on to each segment, and is sent
  with `Cache-Control: no-store`.
- **An event whose handler keeps failing no longer stops every event behind it.** Each one is delivered
  on its own; a failure is retried with a growing backoff (30 seconds, doubling, at most an hour) and
  after 10 attempts the event is set aside as a dead letter: kept, unpublished, for 180 days, counted
  by `cinomni.outbox.dead_lettered` and logged with its id. There is no screen for them yet: list them
  with `SELECT id, event_type, attempts, last_error FROM operations.outbox WHERE dead_lettered_at IS NOT
  NULL`, and retry one by clearing its `dead_lettered_at` and `next_attempt_at`. Events are no longer
  guaranteed to arrive in order when one of them fails. Needs the `DeadLetterOutboxMessages` migration,
  applied at startup.
- **Each download has a folder of its own** (`<staging>/<attempt id>/`). Two releases that name their
  folder alike used to share one, and what a failed one left behind could be imported as the other.
  Downloads already under way keep their folder.
- **An indexer that answers with an error is a failed indexer**, not one with nothing to offer: a Torznab
  `<error>` sent with status 200 (wrong API key, request limit) and an unreadable feed both fail the
  search and the indexer test.
- **Indexer links resolve the same on Linux as elsewhere.** A link such as `/download/1.torrent` was read
  as a file on the local disk and refused.
- **One download that cannot be checkpointed no longer costs every other download its checkpoint**, and a
  large torrent's checkpoint fits (the control channel carries up to 32 MiB either way).
- **Torrents that are v2 only each keep their own identity**; they all shared one before.
- **Import refuses a download whose folder is the staging area itself**, or lies outside it, instead of
  scanning every other download.
- **Subtitles already in a file count as present**, so the catch-up moves on to the files that need one.
- **The calendar reads every title at once**, and a member's page is filled with what they may see
  before it is cut at 500.

- **Transcoding has a lifecycle.** FFmpeg used to be started and forgotten: nothing read its error
  output, so a long conversion could stall once the pipe filled; stopping playback never stopped it;
  any member could start as many as they liked; and each converted copy stayed on disk for the 90 days
  the session row is kept. Now stopping playback stops FFmpeg and removes its output, a stream nothing
  has asked for in five minutes is closed the same way, at most `CINOMNI_MAX_TRANSCODES` streams (4)
  are converted at once and at most `CINOMNI_MAX_TRANSCODES_PER_ACCOUNT` (2) per account, and how
  FFmpeg ended (finished, or failed with its last words) is recorded on the transcode job. A restart
  picks a finished conversion back up and removes a half-done one. A refused request answers `429`
  with `playback.transcode_limit` and a message saying which limit was hit; **a fifth concurrent
  conversion that used to start is now refused**, so raise the limit if your hardware can take it.
  A conversion that fails part way now ends its session instead of leaving the player buffering.
  A stream ends at `Playback:MaxTranscodeLifetime` (6 hours) however busy its player keeps it, and
  as soon as its viewer loses access to the title. A crashed host's leftover FFmpeg is stopped on
  the next start. Every session records why it ended (`endReason` on the session detail), and the
  `429` carries `Retry-After`. `cinomni.transcode.active` no longer drops at the watched threshold
  while the credits are still being converted.
  **Startup now refuses a `Playback:TranscodeRoot` that overlaps the library or the staging area**,
  because Cinomni deletes in that directory on its own.
- **An import could destroy the copy it had just set aside.** A relaunched upgrade found its own
  earlier landing at the library path, took it for an older copy and moved it into the recycle bin,
  on top of the previous copy the bin was keeping. It now recognises its own landing by its whole
  content, and nothing in Import ever deletes or overwrites a file it did not create: the bin numbers a
  second copy instead, and a failed landing only rolls back what it wrote itself.
- **An upgrade that landed on the same path never registered.** Library's unique path counted the
  version being replaced, so the registration failed on every retry and the library went on offering
  a file that was in the bin. Replaced versions are now retired (migration `RetireReplacedVersions`
  retires those of assets already upgraded away) and only live versions must be unique, including for
  assets registered before unit links existed. An asset that was upgraded away no longer plays: its
  streams describe a file that is no longer there.
- **Two titles with the same name and year shared one file.** The second import recycled the first
  title's film as if it were an older copy of itself, so a viewer allowed to see one could end up
  playing the other. Each title now owns its folder: a folder another title already has files in
  (as Import itself recorded them, not only once Library has heard) is never shared, and the new title
  lands in `Title (Year) [xxxxxxxx]`, tagged with the end of its work's id.
- A movie whose release name was longer than a path segment lost its container extension; it keeps it
  now. The path-repair pass moved any file that merely began with a video's name (a second film, an
  extended cut) as its sidecar, and overwrote a sidecar whose new name was taken; it now moves only
  `<name>.…` files that are not videos, and reports the repair blocked, moving nothing, when a sidecar
  could not follow.
- **The opt-in qBittorrent engine could not start the host at all**: the staging directory was only
  registered with the sidecar. With it running, a magnet from an indexer's feed was handed to
  qBittorrent as it arrived, and qBittorrent splits `urls` on line breaks, so a feed could slip a
  second torrent or an internal URL in; the link is now rebuilt from its info-hash, name and valid
  trackers. A `.torrent` it fetched had no size ceiling (now 8 MiB, like the sidecar's); a torrent the
  household had added to the client itself was taken over (it is now adopted only if it saves into
  Cinomni's staging area); and a hostile `.torrent` could throw from the info-hash reader.
- A film restarted from its last saved position whenever the live-update connection dropped and came
  back: the reconnect re-read every cached query, including the one that opens the playback session.
- A playback request that failed answered with the message in `error` and no `message`, so the player
  showed the bare HTTP status text. It now uses the `{ error, message }` envelope like every other route.

- **Anime releases numbered in absolute terms now match on series no provider numbered.** Only
  TheTVDB publishes an absolute ordering, so a series catalogued from TMDB or TVMaze had none at all,
  and a release named `Show - 053` matched nothing, silently: the search found it, the evaluation
  could not identify it, and the title was simply never acquired. When no provider publishes one,
  Cinomni now counts the ordering from the season structure it already has, excluding specials. A
  counted number is recorded as counted, and gives way to a published one whenever a snapshot brings
  it. It assumes scene numbering follows air order, which is right for most anime and is exactly what
  a scene-mapping service exists to correct where it is not.

- Declarative indexers were configured, reported healthy, and silently returned nothing: the search
  path did not pass the definition to the adapter that runs it.
- Library filenames written by an earlier Linux build kept characters the sanitiser should have
  removed; `POST /api/imports/path-repair` fixes them on request, never automatically.

### Security

- **The web client uses `react-router` 7**, which closes an open redirect in `react-router-dom` 6
  that could lead to cross-site scripting, and two advisories fixed only in version 7. `npm audit`
  reports no known vulnerability.
- **An import never follows a symbolic link out of its root.** A torrent can create links; the scan of
  a download skips them, and path confinement resolves them before deciding a path is inside. **If a
  folder inside your library is a link to another disk, landings into it are now refused**: link the
  library root itself instead (see *The storage contract* in [DEPLOYMENT.md](./DEPLOYMENT.md)).
- **The OpenSubtitles API key goes only to the OpenSubtitles API**, not also to the host of each
  download link.
- **`CINOMNI_SIDECAR_CONTROL_TOKEN` is required in every topology.** `docker compose up` refuses to
  start without it; before, only the VPN overlay did. **Set it in `.env` before upgrading**
  (`openssl rand -hex 32`).
- **The sidecar never connects to this machine or its networks.** Peers and trackers in private,
  loopback, link-local, CGNAT and multicast ranges are refused, and a resume checkpoint can neither
  turn that off nor bring remembered peers back. A tracker on your own network is unreachable.
- The test-torrent RPC answers only in the PoC compose file; it wrote 64 MiB per call.
- The application reaches the sidecar directly, never through `HTTP_PROXY`, so the control token
  cannot travel to a proxy.
- The development database listens on loopback only; its password is in the repository.

- **An authenticator code works once.** A code stays valid for up to ninety seconds; one seen over a
  shoulder or relayed by a phishing page could sign in again with it while it lasted, and the code
  that confirmed an enrollment could also complete the next sign-in. Needs the
  `RememberAcceptedTotpStep` migration, applied at startup.
- **Signing in to a disabled account takes as long as a wrong password.** It skipped the password
  check, and the faster answer said the account existed.
- The stored indexer session is bound to the credential that created it through the cipher itself,
  so a changed password cannot reuse the previous account's session, and no password material is
  stored in any column.
- A declarative login is refused over plain `http`, and a login that would carry the password in a
  query string is refused when the definition is uploaded.
- Passwords and usernames are length-bounded before they are hashed. A single permitted login
  could otherwise carry a password the size of the request-body limit and spend several times the
  memory the throttle was sized against.
- A failed sign-in now holds off the next attempt. Before, one wrong stored password meant one
  credential submission per scheduled search, indefinitely.
- **What an account may not see stays out of every answer, not only the library.** The notification
  inbox, "next up", the request list and the "already in your library" reply all consult the same
  content access as the library: a title hidden from you (restricted shelf or above your ceiling) is
  neither named nor linked. A request for such a title goes to an administrator, even from an account
  that approves its own; approving it does not grant access, and the request never shows as available.
  The metadata snapshot routes are now administrator-only.
- **The Spanish ceiling knows every label the provider uses**, and compares them without regard to case
  or spacing. `X` (adult film) and the television-only `13` and `10` used to be unranked, so visible under
  any ceiling; a ceiling of `12` now hides `13` and `X` as well.
- **A session token in a URL is accepted only to read a playback stream**: the one request a `<video>`
  element cannot send a header with. Everything else, the live-update stream included, needs the
  `Authorization` header. Stopping playback as the page closes no longer puts the token in the URL.
- **No outgoing request is logged with its address**: a Discord webhook's token and an indexer's API key
  travel in the URL.
- **Turning two-factor off answers a wrong password and a wrong code the same way**, and neither
  enrolling nor turning it off confirms a password any more.
- **The torrent sidecar refuses a `.torrent` larger than 8 MiB and caps how many calls it handles at
  once.** With qBittorrent, a staging area of `/` adopts no torrent at all.
- **The live-update stream follows the session.** It is checked every 15 seconds and closes on logout,
  a revoked session, a disabled account or changed permissions; the page reconnects as whoever the
  account is now. One account may hold at most 8 such streams, so it cannot take the 64 the installation
  allows from everyone else.

---

## Versioning

Cinomni is one deployable image with its web client inside it, so the version names **the
installation**, not a library API.

### The format

```text
MAJOR.MINOR.PATCH[-STAGE.N][+BUILD]

0.1.0-alpha.1                 an alpha
0.1.0-beta.2                  the second beta of the same version
0.1.0-rc.1                    a release candidate
0.1.0                         the version itself
0.1.0-alpha.1+1f7be88…        a build of 0.1.0-alpha.1 from that commit
```

- No `v` prefix. The same string is the git tag, the `CINOMNI_VERSION` build argument, the `<Version>`
  in `src/Directory.Build.props`, `version` in `web/package.json`, and what `GET /api/system/info`
  reports as `informationalVersion`.
- `STAGE` is one of `alpha`, `beta` or `rc`, always followed by a number that starts at 1.
- `+BUILD` is added by the build, never written by hand: it is the commit the image came from.

Versions sort as [SemVer](https://semver.org/#spec-item-11) says:
`0.1.0-alpha.1 < 0.1.0-alpha.2 < 0.1.0-beta.1 < 0.1.0-rc.1 < 0.1.0 < 0.1.1 < 0.2.0-alpha.1 < … < 1.0.0`.

### What each stage promises

| Stage | Example | New capabilities | Upgrading to the next version | Who it is for |
|---|---|---|---|---|
| **alpha** | `0.1.0-alpha.4` | Still landing, including large ones | Should work unattended; when it does not, the changelog says exactly what to do | People who run it knowingly and report problems |
| **beta** | `0.1.0-beta.1` | Frozen for this version: fixes only | Unattended, from the previous beta or the last alpha | Anyone willing to report problems |
| **rc** | `0.1.0-rc.1` | Frozen: only fixes for blockers | Unattended | Anyone; it becomes the release unless something blocks it |
| **release** | `0.1.0` | — | Unattended; the rules below apply | Everyone |

Every stage keeps two promises regardless: **no data loss that a backup does not recover**, and an
upgrade note in this file for anything an upgrade needs you to do.

### Before 1.0.0 and after

- **`0.x` versions carry no stability promise.** A `0.MINOR` bump may change something you relied on;
  when it does, the release notes open with an *Upgrade notes* section saying what and how.
- **`1.0.0` is the first stable version.** From it on, the rules below are binding.

From `1.0.0`:

- **MAJOR**: an upgrade needs you to do something, or something you relied on is gone. Concretely: a
  removed or renamed environment variable, a changed storage layout, a dropped Compose service, a
  removed HTTP route, a migration that is not safe to run on an existing installation.
- **MINOR**: new capability, upgrade unattended. New endpoints, new modules, new settings with
  defaults that preserve today's behaviour.
- **PATCH**: fixes and security work, no new capability.

### Moving between stages

| From | Next version | When |
|---|---|---|
| `X.Y.Z-alpha.N` | `X.Y.Z-alpha.(N+1)` | Another alpha: fixes and new capabilities |
| `X.Y.Z-alpha.N` | `X.Y.Z-beta.1` | The version's capabilities are complete and its beta criteria (ROADMAP.md, *Release plan*) are met |
| `X.Y.Z-beta.N` | `X.Y.Z-beta.(N+1)` | Fixes only |
| `X.Y.Z-beta.N` | `X.Y.Z-rc.1` | No known defect blocks the release |
| `X.Y.Z-rc.N` | `X.Y.Z` | A candidate has run without a blocker being found |
| `X.Y.Z` | `X.Y.(Z+1)` or `X.(Y+1).0-alpha.1` | A fix release, or the next version's first alpha |

A stage never goes backwards: a blocker found in a beta is fixed in the next beta, not by returning to
alpha.

Two things sit outside all of this and are worth stating so nobody looks for a guarantee that is not
there:

- **The HTTP API is internal.** The web client ships in the same image as the server that answers it,
  so the two are never mismatched, and no compatibility promise is made to a third-party client. What
  the version does promise about is the *deployment* contract: environment variables, the storage
  layout, the Compose topology.
- **Downgrades are not supported at any level.** Migrations run forward on startup and an older
  image does not know the shape the database has moved to. Restoring a backup taken before the
  upgrade is the way back, and the restore refuses a dump whose migration state does not match the
  binary. See *Backup and restore* in [DEPLOYMENT.md](./DEPLOYMENT.md).

### Cutting a release

1. Set the new version everywhere the source names it: `<Version>` in `src/Directory.Build.props`,
   `web/package.json` (`npm version <version> --no-git-tag-version` from `web/` keeps
   `package-lock.json` in step), and the `CINOMNI_IMAGE_TAG` default in `docker-compose.yml`,
   `docker-compose.hwaccel.yml` and `.env.example`.
2. Move the `Unreleased` entries under a new `## [X.Y.Z-STAGE.N] - YYYY-MM-DD` heading, add the
   stage's *Known gaps* or *Upgrade notes*, and leave `Unreleased` empty above it.
3. Merge that to `main` and wait for CI.
4. Tag the merged commit with the version (no `v`) and push the tag.

The tag starts `.github/workflows/release.yml`. It refuses a tag the source disagrees with (step 1)
or that has no section in this file (step 2), then builds and publishes every image on GitHub
Container Registry, stamped with the version, the commit and the build date, and creates the GitHub
release from this file's section, as a *pre-release* for any `alpha`, `beta` or `rc`, with the
compose files and `.env.example` attached.
