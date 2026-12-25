# Storage and cleanup

Cinomni writes to five places: the library, the download staging folder, the conversions (transcodes),
prepared copies and the backup folder. **Console → System → Storage** shows each one.

## What the card shows

For each place: whether it has enough room, the free and total space of **the volume it really sits on**
(not of `/`), the free-space floor, and what Cinomni itself holds there. Sizes are added up in the
background every so often, so the page is cheap to open; **Measure again** asks for a new count now. A hard
link between a download and its library copy is counted once in the on-disk figure and twice in the
logical one, so the two numbers say how much space hard links save you.

The card never shows a folder path. The report is labels and numbers only.

| State | Meaning |
|---|---|
| Enough room | Free space is above the floor. |
| Low on space | Free space is below the floor. Backups, downloads and imports to that place wait (see below). |
| Missing | The folder does not exist. Create it or fix the mount. |
| Cannot be read | The volume's free space could not be read. Writes are **not** blocked on this alone, because a failing measurement is not a full disk. |

## The floor, and what pauses

The floor is **Free space floor (bytes)** under Console → Settings → Storage (5 GiB by default). It is
also what the readiness check uses. It applies to the next reading without a restart.

A volume below its floor is reported as low, here and in readiness. What writes to it waits:

| Writer | Below the floor |
|---|---|
| Downloads | Paused with their progress kept; new ones wait. Seeding goes on. See [Downloads](downloads.md#when-the-disk-is-full-or-away). |
| Imports | Wait and are tried again by themselves, also when a file has to be copied and would not fit. See [Import and storage](import-and-storage.md#when-an-import-has-to-wait). |
| Backups | Refused with the reason *the backup volume is too full*, and tried again by themselves. |
| Conversions | A new conversion and a new prepared copy are refused (`503`, `playback.storage_low`). Direct Play and conversions already running are not affected. |

A volume resumes only once it has a margin above the floor, so a disk
hovering at the limit does not flap between paused and running. When you free space everything goes on by
itself; there is nothing to press. Nothing that is already on the disk is deleted to make room.

## The recycle folder

Imported files replaced by a better copy are set aside in `library/.recycle` and kept. The card shows how many there
are and how large. **Empty the recycle folder** asks for an age in days, shows how many files and bytes
would go and their names relative to the folder, and removes them only when you confirm. It deletes inside
the recycle folder and nowhere else, and never follows a link out of it. The action is recorded in the
[activity log](diagnostics.md#the-activity-log).

To have it done for you, set **Recycle folder retention (days)** in Settings → Storage. `0`, the
default, keeps everything until you empty it. The days count from the moment a file was moved into the folder.

## Prepared copies

Prepared copies are converted ahead of time for files your CPU cannot convert as fast as they play. They are
kept until their space is needed; their budget is **Prepared copy space** under Settings → Playback. The
card lists how many exist and their size.

## Rehearsing a full disk

To see what happens without filling one, start Cinomni with `Storage__AllowSimulation=true` and point
`Storage__SimulationFile` at a text file with lines such as `Library=1000` (bytes of free space; `*=1000`
for every place). The file is re-read every second, so editing it changes the card with no restart. The
console says "simulated for a drill" while it is on. Without `AllowSimulation=true` these settings are
refused and ignored, and the log says so. Do not leave it on.
