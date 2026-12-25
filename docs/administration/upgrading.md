# Upgrading

Cinomni is **alpha**: a new version can need a step of its own, and there is no way back to an older
version once the database has been upgraded. Take the steps below every time.

1. **Read the release notes** for every version between yours and the new one, in
   [CHANGELOG.md](../../CHANGELOG.md) or on the
   [releases page](https://github.com/Cinomni/cinomni/releases). Follow any *Upgrade notes*.
2. **Take a backup, check it and keep it.** In the console, **System → Backups → Back up now**, then
   **Check this set**; or from the command line:

   ```bash
   docker compose exec cinomni dotnet Cinomni.Host.dll backup create
   docker compose exec cinomni dotnet Cinomni.Host.dll backup list      # newest first
   ```

   Write down the timestamp of the backup you just took and the version you are running now
   (**Console → System → Build**). Copy that backup's `.dump` and `.manifest.json` off the machine now, as
   [Backup and restore](backup-and-restore.md#getting-backups-off-the-machine) shows: the daily schedule keeps
   only the newest `CINOMNI_BACKUP_KEEP` (7), and this is the one you need if you go back. The same steps,
   short, are on **System → Build → Upgrading by hand**.

3. **Point to the new version.** First copy `.env` and every compose file you use to a safe place: going back
   needs them. Stay in the folder you already use, and do not run `init-env.sh` again: it makes new secrets, for
   a new installation. Set `CINOMNI_IMAGE_TAG` in `.env` to the new version. It governs every
   image, the `-hwaccel` one included. If you replace compose files instead (a download from the release,
   or `git pull` in a clone), replace every overlay you use as well, not only `docker-compose.yml`.
4. **Pull and restart.** The overlays you use are listed in `COMPOSE_FILE` in `.env`, so no `-f` is needed.
   If you do pass `-f`, name every file, the playback-only one included.

   ```bash
   docker compose pull
   docker compose up -d
   docker compose ps      # wait for "healthy"
   ```

Keep the library's disk mounted during the first start: Cinomni marks the library folder then. If the disk is
away, imports wait until it is back.

The database is upgraded automatically before the application starts serving. This can take a while
after a large upgrade; the health check allows for it.

## Checking the version

**Console → System → Build**, and the footer of every page, show the version, commit and build date.

## Hearing about new releases

Cinomni never updates itself: you decide when, and you do it with the steps above. It can tell you that
there is something to upgrade to, if you ask it to. **The check is off by default, and while it is off
Cinomni asks nobody.** An administrator turns it on by choosing a channel in
**Console → Settings → Updates → Check for new releases**:

| Channel | Which releases it counts |
|---|---|
| Off (default) | None. No request is made. |
| Stable | Finished releases only (`1.2.0`). |
| Beta | Stable, plus `beta` and `rc` prereleases (`1.2.0-beta.1`, `1.2.0-rc.1`). |
| Alpha | Every published release, prereleases of any kind included. |

While Cinomni is in alpha there may be nothing in Stable or Beta, and the console says so.

**Console → System → New releases** then shows the version you run, the newest one in the channel, when the
last check worked, why the last one did not if it failed, and a link to the release notes. Versions are
compared by [Semantic Versioning](https://semver.org/) precedence: `alpha.10` is newer than `alpha.9`, and
`0.1.0` is newer than `0.1.0-rc.1`. A build of your own that is ahead of the channel is told so, not told to
upgrade.

What the check does, and does not do:

- It asks `https://api.github.com/repos/Cinomni/cinomni/releases`, and nothing else, once a day; the
  first time, within a quarter of an hour of turning it on. The address is part of the program and cannot be
  changed by a setting. **Check now** asks at once, at most every five minutes.
- It sends nothing about your installation: not the version you run, no identifier. GitHub sees the address
  the request came from, as any site does.
- After a failure it waits an hour before trying again, and twice as long each time up to a day. When GitHub
  asks for a longer wait, it respects that too, for a day at most.
- The last answer is kept in the database, so it is still there after a restart or without a connection.
  Nothing in Cinomni waits for the check or needs it.
- It never downloads or installs anything and has no access to Docker.

To fix the choice for the installation, set `Updates__Channel` to `off`, `stable`, `beta` or `alpha` in the
environment of the `cinomni` container; the console then shows it and cannot change it.

## Going back

Running an older image against an upgraded database is not supported, so going back means restoring the
backup you took in step 2 of the upgrade, with the older version. In this order:

1. `docker compose stop cinomni`. The daily backup runs inside the application, so while it is stopped no
   backup is taken and none is deleted to make room.
2. Set `CINOMNI_IMAGE_TAG` in `.env` back to the version you came from. If you replaced compose files,
   put the old ones back. Then `docker compose pull`.
3. Make sure the backup you noted is in the backup folder: `docker compose run --rm --no-deps cinomni backup list`
   shows it. If it was removed, copy its `.dump` and `.manifest.json` back into the folder or volume.
4. Check it with the older version: `docker compose run --rm --no-deps cinomni backup check <timestamp>`
   must exit `0`. A backup taken after the upgrade has the new schema and is refused: do not restore one.
5. Restore it with step 3 of [DEPLOYMENT.md, "Restoring"](../../DEPLOYMENT.md#restoring), with `--recreate`:
   the upgraded schema has to be dropped. Use the same `CINOMNI_SECRET_KEY` in `.env`.
6. `docker compose up -d`, then `docker compose ps` until `cinomni` is healthy.

Everything done since the backup (titles added, downloads, accounts, settings) is gone from the database.
The files on disk are still there.

## Building from source

To build the images from a checkout instead of pulling them, add `docker-compose.build.yml`:

```bash
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

A `-f` replaces `COMPOSE_FILE` from `.env`, so add every other overlay you use (the playback-only one, for
instance) to that command as well.

A modified build must point `CINOMNI_SOURCE_URL` at its own source code, as the licence (AGPL-3.0)
requires. `docker-compose.build.yml` passes no build arguments; to stamp a build, use the `docker build
--build-arg` command in [DEPLOYMENT.md §7](../../DEPLOYMENT.md#7-upgrading) ("Which build am I running?"), or
add `args:` in an override file.
