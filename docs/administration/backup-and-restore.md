# Backup and restore

Cinomni backs up **its database** on its own. It does **not** back up **your media**. You need both.

## What is where

| What | Backed up by | Why it matters |
|---|---|---|
| The database | Cinomni, daily | Accounts, the library index, watch progress, requests, monitoring, the reasons behind every decision, download progress. Most of it cannot be recreated. |
| `data/library` (including `.recycle`) | **You** | Your media files and the subtitles beside them. |
| `.env` | **You** | Passwords and keys, including `CINOMNI_SECRET_KEY`: without it, the credentials and keys stored in the database, and two-factor secrets, cannot be decrypted, so a dump needs the same `.env`. Keep it as secret as the backups. |
| `data/downloads`, transcodes | Nobody | Can be downloaded or regenerated again. |

## Automatic database backups

Once a day Cinomni takes a consistent dump of the whole database into the `cinomni-backups` volume, as
two files: `cinomni-<timestamp>.dump` and a `.manifest.json` describing it (with a checksum and no
credentials). The newest seven are kept.

Only the backups this installation made are counted and removed, by the record of them in its own database. Others
in the same folder stay and are listed: those of another installation, sets you copied in, and, after a restore,
the backup you restored and every one taken after it. An unfinished file (`.dump.partial`) that is not its own is
removed only after seven days without a change. Give every installation a folder of its own all the same.
To delete a set yourself, remove both of its files, for example:

```bash
docker compose exec cinomni sh -c 'rm /data/backups/cinomni-<timestamp>.dump /data/backups/cinomni-<timestamp>.manifest.json'
```

| `.env` variable | Default | Meaning |
|---|---|---|
| `CINOMNI_BACKUP_DIR` | a Docker volume | A host folder to write the dumps to instead, so you can copy them elsewhere. **Never inside `CINOMNI_DATA_DIR`.** |
| `CINOMNI_BACKUP_KEEP` | 7 | How many to keep. |
| `CINOMNI_BACKUP_INTERVAL` | `1.00:00:00` | How often. |
| `CINOMNI_BACKUP_ENABLED` | `true` | `false` stops the schedule; manual backups still work. |

> **A backup is a credential store.** It is not encrypted and contains webhook URLs, indexer addresses
> (often with an API key in them), password hashes and session data. Store and copy it as carefully as
> `.env`. There is deliberately no way to download a backup from the web interface.

## When the backup folder is not the one it knows

Once a backup has succeeded, the folder has to hold at least one of this installation's own. If it is missing or
holds none of them, no backup is taken and nothing is written there: a drive that is not mounted looks exactly like
that, and the backup would land on the system disk. The attempt is recorded as failed with
`backup.folder_not_recognized`, shows in the console and under **Needs attention**, and is repeated by itself.

- **The drive is not mounted:** mount it, and restart the container if the folder is a bind mount, because a
  running container does not see a drive mounted later. The next attempt works.
- **The folder is new, or you emptied it on purpose:** press **Use this folder** in **Console → System → Backups**
  and confirm. That takes a backup there at once, is written to the activity log, and the folder is known from then
  on. The button is there after an attempt was refused; **Back up now** makes one. The command line has no such option.

A new installation is never asked. A restored database remembers its earlier backups: if the set it was restored
from, or an earlier one, is in the folder, backups go on without a question. With an empty folder the first one is
refused until you confirm it.

## From the console

**Console → System → Backups** shows, without a terminal:

- the newest backup and what is known about it (see below), which set was last checked and found good, when
  the next one is due, how many are kept and how often one is taken (the last two are settings);
- the last failure with the reason and what to do about it, until a later attempt works. The reasons are
  codes the application keeps stable, such as *the backup volume is too full* or *the backup folder cannot be
  written*; none of them carries a path or a connection detail;
- **Back up now**, which runs on its own and never blocks the application. A second press while one is
  running is answered "a backup is already running";
- every set with its size and whether it has been **checked**. **Check this set** re-reads it against its
  manifest and records the result and who ran it;
- a list of recent attempts, with those whose files are no longer in the folder marked, and what is not covered.

Taking a backup, checking it and restoring it are three different things, and the console keeps them apart:

| What it says about the newest backup | What it means | What to do |
|---|---|---|
| **No backup yet** | None has been taken. | **Back up now**. |
| **Taken, not checked** | The dump was written. Nothing has read it back. | **Check this set**. |
| **Newest one checked** | Its last check read the whole set and it matches its manifest. | Copy it off the machine. |
| **Newest one failed its check** | Its last check failed, even if an earlier one was good. | Do not restore it. Take another; the card says which older set was last found good. |
| **Newest one is missing** | It was recorded and its files are not in the backup folder: a drive that is not mounted, or files that were moved away. | Look at the folder, then **Back up now**. If none of the recorded sets is left in it, see [above](#when-the-backup-folder-is-not-the-one-it-knows). |
| **Cannot tell** | The folder or the record of backups could not be read. | Follow the line under it. |

Checking an older set says nothing about the newest one. A check proves that a set is complete and unchanged
since it was taken; only restoring it proves that it restores. Cinomni never says when a backup was last
restored: that happens with the application stopped and replaces the database that could have remembered it, so
the card says *Not known*.

A newest backup that failed its check, or whose files are missing, is also listed under **Needs attention** and
puts the backup step back on the setup checklist. The diagnostic report carries the same state.

Backups also pause themselves when the backup volume is below its free-space floor
([Storage and cleanup](storage-and-cleanup.md)) and say so as a reason instead of failing half-way.
There is still no download: copy the folder off the machine yourself.

## By hand

Before every upgrade:

```bash
docker compose exec cinomni dotnet Cinomni.Host.dll backup create
docker compose exec cinomni dotnet Cinomni.Host.dll backup list
docker compose exec cinomni dotnet Cinomni.Host.dll backup verify <timestamp>   # re-check the file
docker compose exec cinomni dotnet Cinomni.Host.dll backup check  <timestamp>   # can this build restore it?
```

## Getting backups off the machine

A backup on the disk that failed is not a backup. With the default volume:

```bash
docker run --rm -v cinomni_cinomni-backups:/backups -v "$PWD:/out" alpine \
  sh -c 'cp /backups/cinomni-*.dump /backups/cinomni-*.manifest.json /out/'
```

Or set `CINOMNI_BACKUP_DIR` to a host folder and copy it with the tool you already use.

## Checking that backups run

Every attempt, successful or not, is recorded in the database:

```bash
docker compose exec postgres psql -U cinomni -d cinomni -c \
  "SELECT started_at, outcome, stamp, reason FROM operations.backup_run ORDER BY started_at DESC LIMIT 10;"
```

A failed run is retried within about fifteen minutes. This says that backups are taken; whether one is good is
what **Check this set** or `backup verify` answers.

A dump may take two hours before it is stopped. An installation that needs more sets `Backup__Timeout` (for
example `04:00:00`) in the environment of the `cinomni` service.

## Restoring

Restoring replaces the entire database, so it is a deliberate procedure run from the command line,
not a button. Use the same `CINOMNI_SECRET_KEY` in `.env`. To go back after an upgrade, follow
[Going back](upgrading.md#going-back) instead: it adds the version change around these steps. In short:

1. `backup check <timestamp>` while Cinomni is still running.
2. `docker compose stop cinomni`.
3. Run the restore script shipped in the image, `/app/scripts/cinomni-restore.sh`, which verifies the
   file and refuses to run while the application is still connected.
4. `docker compose start cinomni` and check `/health`.

Follow the exact commands in
[DEPLOYMENT.md, "Restoring"](../../DEPLOYMENT.md#restoring): they matter.

On a new machine, put the set you restore into the new backup folder first. The restored database then knows the
folder; with an empty one, its first backup is refused
[until you confirm it](#when-the-backup-folder-is-not-the-one-it-knows).

Put the media back before the first start as well, with their dates (`rsync -a`, `cp -a` or `tar`) and with the file
`.cinomni-library`. Without them, imports wait until you
[say that the folder is the library](import-and-storage.md#when-the-librarys-disk-is-not-there).

Afterwards, sign everyone out if the backup is old, and re-import anything acquired after it was
taken; the files are still on disk.

Every backup and check asked for from the console is recorded in the
[activity log](diagnostics.md#the-activity-log). A restore is not: it runs with the application stopped, so note
it down yourself.

Practise once in a while by restoring into a scratch database, and start the throwaway Cinomni with a backup folder of
its own and `CINOMNI_BACKUP_ENABLED=false`: its database remembers the same backups, so in the same folder it would
rotate them as its own. The drill is described in
[DEPLOYMENT.md, "The drill"](../../DEPLOYMENT.md#the-drill).
