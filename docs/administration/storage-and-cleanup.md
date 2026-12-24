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
| Low on space | Free space is below the floor. Backups to that place are refused (see below). |
| Missing | The folder does not exist. Create it or fix the mount. |
| Cannot be read | The volume's free space could not be read. Writes are **not** blocked on this alone, because a failing measurement is not a full disk. |

## The floor, and what pauses

The floor is **Free space floor (bytes)** under Console → Settings → Storage (5 GiB by default). It is
also what the readiness check uses. It applies to the next reading without a restart.

A volume below its floor is reported as low, here and in readiness. In this release the one writer that
checks it before it starts is the backup: it is refused with the reason *the backup volume is too full* and
tries again by itself. Downloads, imports and conversions do not yet look at it, so watch the card on a
small disk. A volume resumes only once it has a margin above
the floor, so a disk hovering at the limit does not flap between paused and running. When you free space the
card moves back on its own; there is nothing to press.

## The recycle folder

Files replaced by a better copy are set aside in `library/.recycle` and kept. The card shows how many there
are and how large. **Empty the recycle folder** asks for an age in days, shows how many files and bytes
would go and their names relative to the folder, and removes them only when you confirm. It deletes inside
the recycle folder and nowhere else, and never follows a link out of it. The action is recorded in the
[activity log](diagnostics.md#the-activity-log).

To have it done for you, set **Recycle folder retention (days)** in Settings → Storage. `0`, the
default, keeps everything until you empty it.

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
