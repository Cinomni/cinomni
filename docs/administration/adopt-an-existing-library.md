# Adopt an existing library

You already have films and series on a disk. Cinomni can use them where they are. It reads the folder,
tells you what it believes each file is, lets you correct it, and adds the files to the library when you
say so.

**The folder is only ever read.** Cinomni never moves, renames, writes or deletes anything in it, not when
you add it, not when you remove a title with its files, not on an upgrade and not on a path repair. Adding
a file to the library never starts a search, a download or a notification. That is why the folder can be
mounted read-only.

## Make the folder visible to Cinomni

On a plain installation, the folder is a path the server can read. In Docker, Cinomni sees only what is
mounted into its container. The opt-in overlay `docker-compose.media.yml` mounts one host folder, read-only,
at `/media`, in the application container and nowhere else.

1. In `.env`, set `CINOMNI_MEDIA_DIR` to the host folder that holds your films and series, for example the
   parent of `Films` and `Series`.
2. List the overlay in `COMPOSE_FILE` in `.env`, and start as usual. `scripts/init-env.sh --media <folder>` does
   both steps for a new installation.

   ```bash
   COMPOSE_FILE=docker-compose.yml:docker-compose.media.yml
   docker compose up -d
   ```

   If you installed with `--playback-only`, the playback-only file stays in the list:
   `COMPOSE_FILE=docker-compose.yml:docker-compose.playback-only.yml:docker-compose.media.yml`. A `-f` on the
   command line replaces `COMPOSE_FILE`; if you use it, name every file, or the torrent sidecar, FlareSolverr
   and the egress guard start.

The folder must be readable by the container's user (`CINOMNI_UID`, 1654 by default). Nobody needs write
permission on it.

Cinomni refuses a folder that is, holds or lies inside its own library, the download staging area, the
transcode folder, the prepared copies or the backups, because it deletes files by itself in those. It compares
the paths it sees, links included; the same folder of the server mounted into the container twice, under two
names, is not noticed. `scripts/init-env.sh` checks that. If you edit `.env` by hand, keep `CINOMNI_MEDIA_DIR`
outside `CINOMNI_DATA_DIR` and the backup folder yourself.

The library cannot be moved onto a folder you added either. If `Import:LibraryRoot` is changed to one, to a
folder inside it or to one that holds it, Cinomni starts and writes nothing there. See
[A library that overlaps an adopted folder](import-and-storage.md#a-library-that-overlaps-an-adopted-folder).

## Add a folder

Open **Console → Library folders** and choose **Add folder**.

- The folders directly under `/media` are offered as shortcuts. Choose one, or type the whole path as the
  server sees it.
- If the folder cannot be used, the reason is shown next to the path: it is not absolute, does not exist,
  is a file, cannot be read, is a system folder, or overlaps the library or another folder you added.
  Each says what to change.
- **Add new files automatically** is off by default. Leave it off for the first pass.

You can add several folders, for example one for films and one for series. Each has its own scan, its own
files and its own switches.

## Scan

**Scan now** reads the folder. A scan works in small batches, shows its progress, can be cancelled, and
carries on where it was if Cinomni restarts. Only one scan of a folder runs at a time.

The first scan **only proposes**. Nothing is added to the library until you add it. A later scan opens only
what is new or changed; a file that has not changed is not read again. A file that was renamed or moved
inside the folder keeps what you decided about it.

Cinomni scans the library and every enabled folder once a day on its own. **Console → Settings → Import →
Library folder scan** changes how often, and zero turns it off. The switch **Scan this folder** on a folder
pauses just that one.

Left out without being counted as problems: samples, extras and trailers folders, `.recycle`, `@eaDir`,
`lost+found`, hidden files, partial downloads (`.part`, `.!qB` and the like), files that are not video, and
very small files (under 50 MiB for a film and 8 MiB for an episode, `Import__MinVideoBytes` and
`Import__MinEpisodeBytes`). Links to a file already seen count as the same file, and a link that leaves the folder is
skipped.

**Skipped**, under the result of the last scan, lists these entries by reason. Look there first when a file you
expected is not in the table. Each reason has its exact total and the first 50 names, relative to the folder. The
list is kept with the scan, so it is still there after a restart, and only administrators can read it. A scan made
before this release has the totals and no names; scan again to get them.

## Review what Cinomni understood

The table shows each file with the path inside the folder, **Understood as** (title, year, season and
episodes, and how sure it is), and its state. The chips above the table filter by state and show the
counts.

| State | Meaning |
|---|---|
| Ready to add | Cinomni is sure what it is and it is not in the library yet. |
| Needs review | A person has to say what it is, or the reason it waits has to go away. The reason is written under it. |
| Being added | Accepted. It waits for its title, or for the episode list of its series, to exist. |
| In the library | Playable. |
| Extra copy | Another copy or edition of something the library already plays. It says which, and of what. |
| Left out | You left it out, or its title was removed from the library. |
| Missing | It was here and the disk no longer has it. |
| Unreadable | It could not be read as a video. |

A file is **sure** only for a provider id in the name of the file or its folder (`{tmdb-603}`,
`[tvdbid-71663]`, `[imdbid-tt0133093]`), an id in the `.nfo` beside it, or an exact title and year. Anything
else waits for you, with up to five candidates and the reason: no year, several titles fit, nothing found,
the episode is unknown, or the provider did not answer. A provider that is down is not a wrong file. It
stays pending and the next scan, or **Match again**, tries once more.

With no metadata provider configured, a film can still be added by its file name: choose **Correct**, open
**Use a name you type**, and confirm the title and year. A series needs a provider; TVmaze is on by default and needs no key.

### Correct a file

**Correct** opens what Cinomni found, with poster, title and year, and a search that is the same as the one
of **Add**. Choose the right title and, for an episode file, check the season and the episodes in it. One
file can hold several episodes, such as `1-2`. Select several files and choose **Set title** to give them
all the same title.

By default a choice only changes what is proposed, and the file becomes ready to add. Tick **Add to the
library right away** to add it at once. A choice you made is kept by every later scan.

The choice also answers for the other files of the folder with the same title in their names: those still
waiting because of the title become ready to add. Name one episode of a series and the rest follow. They
are proposed, not added.

**Leave out** hides a file from the folder's proposals. **Take back** undoes it.

## Add to the library

**Add N ready files** adds everything the scan was sure about. To add only some, select them in the table
and choose **Add to library**. A confirmation says what will and will not happen before anything is done.

What happens: the titles are created in the catalogue, not monitored; artwork and episode lists are fetched;
the files become playable from where they are. What does not: no file is moved, renamed, written or deleted,
nothing is searched for or downloaded, nobody is notified, and subtitles are not written next to your files.
Subtitle files beside a video are listed and play. They are read once, when the file is added.

Files that could not be added are listed afterwards, each with the reason.

With **Add new files automatically** on, later scans add new files they are sure about. Doubtful files
always wait.

### Copies and editions

When two files are the same film or episode, one plays and the others are listed as **Extra copy**, with
what differs: same content, another quality or another edition. **Use this copy** swaps them. If the one
that plays goes missing, a scan offers the best remaining copy.

### Upgrades

A file you adopted counts as satisfied. Cinomni does not look for a better version of it.

## When a file goes missing

When a scan finds that a file is gone, the file is shown as **Missing**. Its title says **File missing**
wherever it appears, with what to do on its page, it cannot be played, and nothing is downloaded again, even
if the title is monitored. The library's availability filter lists every title in that state. Put the
file back and the next scan offers it again with the same identity and everybody's watch progress. A file
that was renamed or moved inside the folder is followed, not lost. **Forget** drops the record of a file
that will not come back.

Two situations stop a scan from marking anything, so that an unmounted disk does not empty the library:

- **The folder cannot be reached**, or it is empty although it held files. The scan fails with a message and
  changes nothing. Check the mount and scan again.
- **Many files are gone at once** (more than ten and more than a fifth of the folder). The scan finishes and
  asks you to **Confirm** the missing files. Confirming scans again and marks what is still not there.

## Remove a folder

**Remove folder** makes Cinomni forget the folder and the files it added to the library. **Nothing is
deleted from the disk.** Titles that only had files from this folder show as unavailable. Watch progress is
kept.

Removing a title from Cinomni with **Also delete the files from disk** does not delete an adopted file either. The record is
retired and the file is left alone, and the next scan does not bring the title back.

## Limits

- Cinomni reads up to 200,000 files per folder, 32 levels deep. A larger folder fails the scan with a
  message. `Import__LibraryFolders__MaxFiles` and `Import__LibraryFolders__MaxDepth`, set for the application
  container, raise the limits.
- Subtitle files beside a video are read once, when it is added. Files added later are not noticed.
- Adopted folders are read-only in this release. There is no option to allow writes.
