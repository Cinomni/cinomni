# Troubleshooting

## Where to look first

1. **Console → System → Needs attention**: everything that needs a person, with the cause, since when, what happens
   next by itself and where to deal with it. The count is also on **Administration** in the navigation.
2. **Console → System → Readiness**: which part is unhealthy.
3. **Activity** for a title that does not arrive: its attempts, download and history, each with a
   reason.
4. **Console → Operations → Failed commands**: background work that failed, with the error and a
   **Retry** button.
5. **The logs**:

   ```bash
   docker compose logs -f cinomni
   docker compose logs -f torrent-sidecar
   ```

## Health checks

| Path | Answers |
|---|---|
| `/health/live` | Is the process alive? Used by the container health check. |
| `/health/ready` | Is it worth sending requests? `503` when the database is unreachable; `Degraded` when the torrent engine is down or storage is low. |
| `/health` | Same as `/health/ready`. |

The checks are `postgres`, `sidecar`, `library-storage` and `transcode-storage`. `sidecar` is the download
engine: *Degraded* when it does not answer, unless an administrator chose to only play and nothing is being
downloaded or acquired, when nobody needs it and it is *Healthy*. Storage is
*Degraded* below the free-space floor (5 GiB by default), and *Unhealthy* when the folder has disappeared (typically an unmounted
disk).

## Common problems

| Problem | What to do |
|---|---|
| `docker compose up` refuses to start and names a variable | Set that variable in `.env`: `POSTGRES_PASSWORD`, `CINOMNI_TORRENT_EGRESS` and `CINOMNI_SIDECAR_CONTROL_TOKEN` are required; `VPN_SERVICE_PROVIDER` too with the VPN overlay. |
| `permission denied` on the data folder, in the log or in a failed backup or import | The containers run as `CINOMNI_UID`:`CINOMNI_GID`, and the folder belongs to someone else. Find the account with `docker compose exec cinomni id`, then give it the folder: `sudo chown -R 1654:1654 data` (or your own ids, if `.env` says so). The sidecar must run as the same account or hard links fail. The same applies to `CINOMNI_BACKUP_DIR`. `scripts/init-env.sh` creates the folders for the account it writes to `.env`. After changing the account, remove the transcode volume (see below). |
| The `cinomni` container exits saying a storage root *is not writable* | The data folder does not belong to `CINOMNI_UID` (1654 by default), or its disk is read-only or full. `sudo chown -R 1654:1654 data`, or set `CINOMNI_UID`/`CINOMNI_GID` to the owner. |
| The sidecar exits saying `/data/downloads` is not writable | Same cause, on the downloads folder. |
| `cinomni` never becomes *healthy* | Look for a migration error in `docker compose logs cinomni`. The application does not serve until its database is up to date. |
| Log warns that a hardlink *is not possible* (`EXDEV` or `EPERM`) | Every import will copy. `EXDEV`: library and downloads are on different filesystems. `EPERM`: the two containers run as different users. See [Import and storage](import-and-storage.md). |
| Adding a title says a provider *did not answer* | The provider (TMDB, TheTVDB) is down or slow. Nothing was changed; search again in a few minutes. It is not the same as *No results*, which means the providers answered and found nothing. |
| Adding a movie finds nothing / says no metadata provider | Set a TMDB key (and TheTVDB for series) in `.env` or **Console → Settings → Metadata**. |
| Saving an indexer credential or metadata key fails because the server has no **master key** | The master key is `CINOMNI_SECRET_KEY`. Set it in `.env` and restart. Cinomni refuses to store credentials unencrypted. |
| A subtitle cannot be synchronized because that is **turned off on this server** | `Subtitles__Sync__Enabled=false` is set for the application container. Remove it and recreate the container. |
| Stored credentials show as *not configured* after a change | `CINOMNI_SECRET_KEY` changed or was lost. Put the old key back, or enter the credentials again. |
| Searches return nothing | See [Indexers](indexers.md#when-searches-find-nothing). |
| Downloads are paused with *Network held* | The VPN tunnel is not verified. **Console → System → Torrent egress** shows the reason; downloads resume on their own when it is back. See [Downloads](downloads.md#through-a-vpn). |
| Resuming a download fails with `downloads.network_held` | Under the `block` policy a held download is released only by the tunnel coming back. |
| Downloads are paused and nobody paused them, or resuming one fails with `downloads.storage_low` | The downloads disk is below the free-space floor. Free space (or lower **Free space floor** in Settings → Storage): they go on by themselves within a minute. See [Downloads](downloads.md#when-the-disk-is-full-or-away). |
| `downloads.storage_unavailable`, `import.library_unavailable` or `import.staging_unavailable` | The disk of that folder is not mounted, cannot be written to, or the downloads folder is empty although it should not be. Mount it again. Downloads go on at once and imports within the hour; no restart is needed. |
| *The configured library cannot be used*, or an import waits with `import.library_not_recognised` | The library folder has neither the file `.cinomni-library` nor the files on record, as when its disk is not mounted. Mount it: everything goes on by itself. If the folder is the library from now on, confirm it in **Console → Library folders**. See [Import and storage](import-and-storage.md#when-the-librarys-disk-is-not-there). |
| *The folder for downloads cannot be used* (or for converted video, prepared copies or backups) | It is, holds or lies inside a folder you adopted, where Cinomni never writes. Give it a folder of its own in the configuration and restart, or remove the adopted folder. |
| *The configured library cannot be used*, or an import waits with `import.library_conflict` | `Import:LibraryRoot` is, holds or lies inside a folder you adopted, where Cinomni never writes. Point it at a folder of its own and restart, or remove that folder from **Console → Library folders**. Imports go on by themselves. See [Import and storage](import-and-storage.md#a-library-that-overlaps-an-adopted-folder). |
| An import waits with `import.storage_low` | The library disk is below the floor, or the file has to be copied and would not fit. Free space; it is tried again by itself. |
| An import waits with `import.probe_unavailable` | ffprobe could not be run or did not finish. Look for it in the log; it comes with the image, so a custom image or a very slow disk is the usual cause. |
| An import ended with `import.staged_files_gone` | The downloaded files were deleted before they were imported. The title searches again by itself. |
| An import ended with `import.unreadable_media` | The release was not a playable video. It is not chosen again, and the title looks for another one. |
| A download failed with `downloads.metadata_timeout` | Nobody answered for that magnet link. Another release is searched for. See [Downloads](downloads.md#stalls-and-seeding). |
| A title says it searches again later, with a reason about the disk, the engine or an indexer | Nothing is wrong with the release. Fix what the reason names, or press **Retry now** on the title not to wait. |
| The player says the server is low on disk space and cannot convert this video | The transcode disk is below the free-space floor. Free space (or lower the floor in Settings → Storage). Videos that play without conversion still work. See [Transcoding](transcoding.md#limits). |
| A search says an indexer failed or is *backing off* | It failed a recent search and is left out until the time it says; **Test now** on it ends the wait. See [Indexers](indexers.md#when-an-indexer-stops-answering). |
| A title **gave up** and nothing happens | It is not searched again by itself. Fix the cause the goal names and press **Retry now**, or choose a release by hand. `GET /api/operations/attention` lists these. |
| Failed background tasks in **Console → Operations** | They ran 5 times (12 for imports and downloads) and stopped. `POST /api/operations/commands/{id}/retry` gives one a fresh set once the cause is fixed. |
| Transcodes fail after changing `CINOMNI_UID` | The transcode volume belongs to the old user: `docker compose down`, `docker volume rm cinomni_cinomni-transcodes`, start again. |
| *Hardware transcoding: no … backend passed its test* | Expected without a GPU overlay, and on Docker Desktop. Otherwise see [Transcoding](transcoding.md#the-hardware-test). |
| The player says the server (or your account) is converting as many streams as it can | The transcode limits were reached; see [Transcoding](transcoding.md#limits). |
| 4K/HDR buffers | The server converts too slowly: more CPU and memory, or a GPU. |
| Everyone is locked out after too many sign-in attempts behind a proxy | The proxy is not declared, so everyone shares one address. See [Networking](networking.md#tell-cinomni-about-the-proxy). |
| An administrator lost the two-factor device and the recovery codes | See [DEPLOYMENT.md, "If you are locked out of an account"](../../DEPLOYMENT.md#if-you-are-locked-out-of-an-account). |
| Backups fail, naming `pg_dump` | The image was modified; backups are not running. Every attempt is in `operations.backup_run`. |
| **System → Backups** says *Newest one is missing* | The files of the newest recorded backup are not in the backup folder. Check that `CINOMNI_BACKUP_DIR`, or its drive, is mounted. If you moved the files away on purpose, take another with **Back up now**. |
| **System → Backups** says *The backup folder holds none of the backups made here* | The backup drive may not be mounted, or the folder was changed or emptied. Nothing is written until the folder is back or you press **Use this folder**. See [Backup and restore](backup-and-restore.md#when-the-backup-folder-is-not-the-one-it-knows). |
| **System → Backups** says *Newest one failed its check* | That set does not match its manifest or could not be read. Do not restore it. Take another, check it, and look at the drive the folder is on. |
| **System → Backups** says the backup volume is too full | Free space on that volume or lower the floor in Settings → Storage. The next attempt follows by itself once there is room. |
| A storage area is *Low on space* | Downloads, imports and backups to it wait until free space is back above the floor plus a margin, then go on by themselves. Free space, or lower **Free space floor** in Settings → Storage. See [Storage and cleanup](storage-and-cleanup.md). |
| A link or bookmark opens *Page not found* | The address does not exist in this version: it is mistyped, or it was made for a page that has moved. Use the links on that page, or the side bar. |
| I only play media and Readiness complains about the torrent sidecar | Press **I only want to play my own media** on the setup checklist. As long as nothing is being downloaded or acquired, the engine then shows *Not used* and Readiness no longer waits for it. If it still says *Degraded*, a title or a transfer still needs the engine: see **Activity**. To leave the engine out altogether, start with the [playback-only overlay](../getting-started/installation.md#playback-only), or set `Downloads__Engine=None`. |
| The setup checklist is still on **System** | Each step says why. Skip what you do not want with **Later**, or **I only want to play my own media**. |
| Log says *Using an ephemeral key repository* | Harmless and expected. |

The complete list of log messages, and every reason the VPN check can report, is in
[DEPLOYMENT.md §10](../../DEPLOYMENT.md#10-health-logs-and-troubleshooting).

## Asking for help

Attach a [diagnostic export](diagnostics.md) from **Console → System → Diagnostics**: it holds no secret, path, name or title, and you read all of it before saving. See also [Getting help](../getting-help.md) for what else to include in a report.
