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

3. **Point to the new version.** Set `CINOMNI_IMAGE_TAG` in `.env` to the new version. It governs every
   image, the `-hwaccel` one included. If you replace compose files instead (a download from the release,
   or `git pull` in a clone), replace every overlay you use as well, not only `docker-compose.yml`.
4. **Pull and restart.** The overlays you use are listed in `COMPOSE_FILE` in `.env`, so no `-f` is needed.
   If you do pass `-f`, name every file, the playback-only one included.

   ```bash
   docker compose pull
   docker compose up -d
   docker compose ps      # wait for "healthy"
   ```

The database is upgraded automatically before the application starts serving. This can take a while
after a large upgrade; the health check allows for it.

## Checking the version

**Console → System → Build**, and the footer of every page, show the version, commit and build date.

Cinomni does not update itself and does not check for new releases: you decide when.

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
