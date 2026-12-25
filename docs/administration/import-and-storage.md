# Import and storage

When a download finishes, Cinomni imports it: it finds the video files, matches them to the title or
the episodes, probes their streams with ffprobe, and places them in the library.

## Hardlink or copy

Cinomni **hardlinks** a finished download into the library: the same bytes appear in both folders,
using the space once, and the torrent can keep seeding. This only works when:

- the downloads and library folders are on **the same filesystem**, and
- both containers run as **the same user** (`CINOMNI_UID` / `CINOMNI_GID`).

When either is not true, the import **copies** the file instead: it still works, but it takes twice
the space until the download is removed. Cinomni checks this at every start and warns in the log; each
import job also records, file by file, whether it hardlinked or copied (**Console → Imports**, open a
job, *File operations*).

The packaged `docker-compose.yml` mounts one host directory at `/data` in both containers, which
satisfies both rules. Keep it that way if you change the layout, and keep the path identical in both
containers. [DEPLOYMENT.md §4](../../DEPLOYMENT.md#4-the-storage-contract) has the full contract.

## Library layout and naming

Imported files live under `library/`, one folder per title. Series are named from the catalog title.
For movies, **Console → Settings → Import → Movie file names** chooses:

| Value | Result |
|---|---|
| `ReleaseName` | Keep the downloaded file name. |
| `TitleYear` | Name the folder and file from the catalog title and year. |

A change applies to new imports only. File names are cleaned of characters that are unsafe on disk.

An import never takes the place of a file that plays something else. If you said under **Console → Library
folders** that a file is another episode than its name says, or left it out, the next download of the episode
in the name lands beside it, in a folder with a tag after the title: `Harbour Watch (2014) [1f2e3d4c]`. The same
happens with a file that holds several episodes while it is the only one with any of the others. When that name
is taken in the same way the tag gets a number, `[1f2e3d4c-2]`. After nine of them the file is not imported and
the job under **Console → Imports** says why.

## Season packs

A download that contains a whole season is one import job that matches every episode file inside it.
Open the job under **Console → Imports** to see every file it matched.

## The recycle folder

When an upgrade replaces a file that Cinomni imported, the old one is moved to `library/.recycle`, never
deleted. **By default nothing empties that folder**: deleting the only copy of something is left to you.
Review it from time to time, and include it in your backups.

It does not matter whether both have the same name. The job of the new file under **Console → Imports** lists
the move. Subtitle files beside the old one stay where they are. Somebody who is watching it at that moment may
have to press play again.

The old file stays where it is, and the next scan lists it under **Console → Library folders**, when:

- it is not certain that Cinomni put it there: you adopted it, placed it by hand, wrote another file over it or
  put another one under its name;
- you moved it back out of the recycle folder. From then on it is a file you put there yourself;
- it holds something that no other file does. A file with two episodes stays until both have been replaced;
- you have said since that it is something else, or left it out;
- it is not in the current library folder, or is reached through a link inside it; or
- the library folder could not be written to for several hours after the upgrade.

Earlier versions moved the old file only when the new one had the same name. What they left in the library
stays there until its title is upgraded again; you can delete it yourself.

**Console → System → Storage** shows how much is in it and lets you empty it: **Empty the recycle folder**
asks for a number of days, shows how many files and bytes that would remove and which, and removes them only
when you confirm. It deletes inside `.recycle` and nowhere else, never follows a link out of it, and is
recorded in the activity log. To have it done for you, set **Recycle folder retention (days)** under Settings →
Storage; `0`, the default, keeps everything for ever. The days count from when the file was moved there. See [Storage and cleanup](storage-and-cleanup.md).

## Symbolic links

A symbolic link inside the library or downloads folder must point inside that same folder. Cinomni
refuses to import through a link that leads elsewhere, because a torrent can contain links. To keep
the library on another disk, point the **root** (`CINOMNI_DATA_DIR`) at that disk rather than linking
a subfolder to it.

## Files that go missing

Once a day Cinomni compares the library with the disk (**Console → Settings → Import → Library folder
scan**). A file that is gone is marked as missing: its title is no longer offered as playable, and it is
**not** downloaded again by itself. Put the file back and the next scan offers it again, with everybody's
progress. A video that was placed in the library folder by hand is listed for review and is never
renamed or deleted by Cinomni. That includes one you put in the place of a file Cinomni imported, under the
same name: its title plays it from the next scan on, and it is yours. An upgrade lands beside it instead of
moving it to the recycle folder. Once you delete it, its name is free for the next import.

When a file with two episodes is replaced by a better file of only one of them, the other episode is not
playable any more. It is not downloaded by itself either: use **Find releases** beside it.

When the folder cannot be read, or many files are gone at once, nothing is marked: the scan says so and
waits for an administrator to confirm. A disk that was not mounted does not empty the library. The page for
this is **Console → Library folders** ([Adopt an existing library](adopt-an-existing-library.md)).

## Delete a title's files

**Remove** on a title, with **Also delete the files from disk**, deletes the files Cinomni imported for it: the
one that plays and any older copy that an upgrade left elsewhere in the library. It also deletes an imported file
that you gave to the title under **Console → Library folders**, even if it is only an extra copy. What is in the
recycle folder stays there. These files are never deleted, even if they are at a path the title used:

- a file that you gave to another title since, or that another title was imported to. It stays when that other
  title is removed without its files, too;
- a file you left out, until you take it back;
- a file you put there yourself, wrote over an imported one or moved back out of the recycle folder;
- a file in a folder you [adopted](adopt-an-existing-library.md).

In doubt a file stays. Cinomni deletes one only if it is still what an import wrote down when it landed it: the same
beginning, the same size and the same date. A file that was edited, or copied back without its date, does not count
as that any more.

Keeping one of these is not an error: the deletion counts as done, the [activity log](diagnostics.md#the-activity-log)
says how many files stayed, and **Console → Library folders** lists each with the reason. Delete by hand those you do
not want. If you renamed or moved an imported file by hand and no scan has passed since, Cinomni does not find it and
it stays: choose **Scan now** before you remove the title, or delete it yourself.

Cinomni looks at each file again at the moment it deletes it, so this also holds when the deletion had to wait.
It waits while the disk is not mounted, is read-only or cannot be written to: it is tried again for some hours and
is then listed under **Console → System → Needs attention**, where it can be repeated. Until then the files are
listed as left out in **Console → Library folders**, and the title does not come back because of them.

An empty library folder looks the same as a disk that is not mounted, so nothing counts as deleted while it is
empty.

## When the library's disk is not there

Cinomni puts a small file named `.cinomni-library` in the library folder and remembers what is in it. Leave it there.
Before it writes, it looks for that file. When the folder does not have it, and does not have most of the files on
record either, it is not taken for the library: that is how a mount point looks while its disk is away. Nothing is
imported, moved, renamed or deleted until the disk is back, and then everything goes on by itself within ten minutes.
This does not depend on having titles in the library, and a restart does not change it. A new installation takes the
folder it finds at its first start; mount the disk before that, or confirm it afterwards.

If the folder is the library from now on, because the disk was replaced or you start again somewhere else, make the
folder if it is not there, open **Console → Library folders** and choose **Use the configured folder as the
library**. Imports go there from then on. Titles whose files are not in it show as missing after the next scan; no file is deleted. The confirmation is in the
activity log.

## Move the library

`Import:LibraryRoot` (`Import__LibraryRoot` as an environment variable) says where the library is. The packaged
installation fixes it at `/data/library` and moves with `CINOMNI_DATA_DIR`, which changes nothing Cinomni can
see. Where the path itself changes:

1. Stop Cinomni.
2. Move the whole folder, keeping what is inside it as it is, `.cinomni-library` included. If you have to copy it,
   keep the dates: `cp -a` or `rsync -a`. A copy with other dates plays, but nothing shows any more that Cinomni put
   the files there, so an upgrade or a removal leaves them for you to delete. When a new disk is mounted over the old
   folder, leave nothing in that one, `.cinomni-library` least of all: with it, the folder still looks like the library
   when the disk is away.
3. Point `Import:LibraryRoot` at the new place and start.

Cinomni scans the library after the start, unless you paused its scan; then choose **Scan now**. Each file it
finds in the same place inside the new folder keeps its title, its subtitles and everybody's progress, and plays
from there. Until the scan has passed over a file, it cannot be played. If you copied the folder and left the old
one in place, Cinomni goes on playing the old files until they are gone.

A title you remove with its files after the move loses them from the new folder, older copies included, whether a
scan has been there or not. Files that are still in the old folder are not deleted: when you have adopted that folder
they are yours, and otherwise the deletion ends under **Console → System → Needs attention**.

### A library that overlaps an adopted folder

Cinomni never writes to a folder you [adopted](adopt-an-existing-library.md). If the configured library is one,
is inside one or holds one, also through a link, nothing is written to it: no import, no upgrade, no path repair,
no emptying of the recycle folder and no deletion. The rest of Cinomni works, and what is in the library plays. The
same folder of the server mounted into the container twice, under two names, is recognised by `.cinomni-library` when
you add it, up to two folders deep. Keep the two apart in `.env` all the same.

The folders for downloads, converted video, prepared copies and backups may not be in an adopted folder either.
If the configuration puts one there, nothing new is written to it, and **Needs attention** says which.

**Console → System → Needs attention** and **Console → Library folders** name the folder in the way. Do one of
these:

- point `Import:LibraryRoot` at a folder of its own, or back at the last one in use, which **Library folders**
  shows, and restart; or
- if that folder is to be the library, remove it from the library folders. No restart is needed if the folder exists.

Imports wait in the meantime, however long it takes, and go on by themselves within ten minutes. A title that was
removed with its files keeps them: the deletion is tried again for some hours and is then listed under **Needs
attention**, where it can be repeated.

The same message appears when two running copies of Cinomni share a database and are configured with different
libraries.

## Library path repair

Earlier builds could write some file names without cleaning them. **Console → Imports → Library path
repair** lists the stored files whose name would change. The list is a preview computed without
touching the disk; confirm to rename them.

## When an import has to wait

An import that cannot run now is not a failure. It waits, says for what, and is tried again after a minute,
then after longer, up to once an hour. No restart is needed. It waits when:

- the library or the downloads folder cannot be reached, or the downloads folder is empty when it should not be,
  which is how a folder looks when its disk is not mounted;
- the library folder [is not the one Cinomni has been using](#when-the-librarys-disk-is-not-there);
- the library disk is below the free-space floor, or a copy would take it below;
- ffprobe could not be run, or did not finish in time;
- a file could not be linked or copied;
- the configured library [overlaps an adopted folder](#a-library-that-overlaps-an-adopted-folder).

After about a week of waiting it stops, tells its title why, and is left for you. Only a library folder that is not
recognised, or that overlaps an adopted one, is waited for without a limit.

The title waits with it. Nothing already in the library is moved or deleted meanwhile.

## When an import fails

**A file that is not a video** (ffprobe can make nothing of it, it has no picture, or it has no length) is
never added to the library. The release is to blame, so the title looks for another one.

**A file whose content is already in the library** is not added again.

**An import nobody waits for any more** is not carried out: the title was met by another release, was given
up, or was removed. What had already landed stays.

An interrupted import (a restart in the middle) resumes on the next start with the files it had not landed.
One that is interrupted, or fails for no known reason, five times is left for you.

The job's page shows its history with the reason. An administrator can decide about a job that has not
finished; each decision is recorded in the [activity log](diagnostics.md#the-activity-log):

| Request | What it does |
|---|---|
| `POST /api/imports/{id}/retry` | Tries again now, even if its title no longer waits for it. |
| `POST /api/imports/{id}/rematch` | Says what files are, when their names do not: `{"files":[{"seq":0,"unitIds":["…"]}]}`, with the title itself for a film, or episodes of one season. Also works on a finished import that left a file out. |
| `POST /api/imports/{id}/discard` | Gives the import up: `{"deleteFiles":true}` or `false`. |

Discarding with the files deletes them from the downloads folder, never from the library. A torrent that
still has to be seeded keeps them until its seeding limit is met, and one that another title uses keeps them.

See also [Troubleshooting](troubleshooting.md).
