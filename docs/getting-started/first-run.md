# First run

## 1. Create the administrator

Open `http://127.0.0.1:8080` on the server itself (or through an SSH tunnel). On a fresh installation
the page asks you to **create the administrator account**: pick a username and a password of at least
8 characters, then **Create account**.

Do this before Cinomni is reachable from any other machine. The setup page is open to whoever reaches
it first, and the first account becomes the administrator.

## 2. Follow the checklist

Open **Administration** (the server icon in the side bar). The **System** page starts with **Finish setting
up** for as long as something is left. Each step is worked out from the installation itself, never from a
box you ticked: storage that accepts writes and has room, a secret key, a working metadata provider,
backups being taken, two-step sign-in, your media in the library, and (if you download) an indexer, the download
engine, a quality profile and subtitle languages. A step says why it is not done and links to where to
fix it. **Later** leaves a step alone without hiding it, and **Take up again** brings it back.

**Play first.** If you only want to play media you already have, press **I only want to play my own
media**. The acquisition steps are left out of the list at once and nothing is removed; **Add downloading
back to the list** undoes it. From then on, and as long as nothing is being downloaded or acquired, the System
page shows the download engine as *Not used* and does not report it as a fault when it does not answer. An
installation started with the
[playback-only overlay](../getting-started/installation.md#playback-only) never needs the download engine.
Put your files under `data/library` and review and add them from **Console → Library folders** (the entry *Cinomni library*), or mount a folder you already have with `docker-compose.media.yml` (see [Adopt an existing library](../administration/adopt-an-existing-library.md)).

An administrator who opens Home with an empty library finds a link to this checklist there; a member sees
that the library is still being set up.

## 3. Check that it is healthy

Below the checklist the **System** page shows:

- **Readiness**: the database, the torrent engine and the storage folders. Everything should be
  healthy. A check that is not says in one line what it means and what to do; more is in
  [Troubleshooting](../administration/troubleshooting.md).
- **Storage** and **Backups**: see [Storage and cleanup](../administration/storage-and-cleanup.md) and
  [Backup and restore](../administration/backup-and-restore.md). Press **Back up now**, then **Check this
  set**, before you add anything you would hate to lose.
- **Torrent egress**: whether torrent traffic goes directly over your connection or through a
  verified VPN tunnel.
- **Build**: the version you are running, and the steps for upgrading by hand.
- **Diagnostics**: the report to attach when you ask for help; see
  [Diagnostics](../administration/diagnostics.md).

## 4. Connect your sources

Work through this list in order. Each step switches on part of the pipeline; none of them is needed
to start the application, and none of it applies to a playback-only installation.

1. **Metadata.** Under **Console → Settings → Metadata**, enter a TMDB API key (movies need it) and a
   TheTVDB key (it gives series their seasons and episodes; without it TVmaze is used), unless you set them in `.env`. Keys
   entered here are stored encrypted, so `CINOMNI_SECRET_KEY` must be set.
2. **Indexers.** Under **Console → Indexers**, add at least one place to search for releases. See
   [Indexers](../administration/indexers.md).
3. **Profiles.** Under **Console → Profiles**, check the acquisition profiles: which qualities are
   acceptable and at which one Cinomni stops upgrading. See
   [Profiles and decisions](../administration/profiles-and-decisions.md).
4. **Subtitles** (optional). Set the wanted languages under **Console → Settings → Subtitles**, with an
   OpenSubtitles or SubDL key configured. See [Subtitles](../user-guide/subtitles.md).
5. **Notifications** (optional). Under **Console → Channels**, add a Discord or webhook channel. See
   [Notifications](../administration/notifications.md).

## 5. Add your first title

Use **Add** to find a movie or a series and add it with monitoring on. Cinomni searches your
indexers, picks a release, downloads it, imports it and makes it playable. You can follow each step on
**Activity** and on the title's own page. See [Adding movies and series](../user-guide/adding-titles.md).

## 6. Invite the household

Under **Console → Users**, create an account for each person, as a *Member* unless they should run the
installation. Decide whether each one can request titles and whether their requests need your
approval. See [Users and access](../administration/users-and-access.md).

## 7. Before you rely on it

- Protect your own account with [two-factor sign-in](../user-guide/account.md), and store the
  recovery codes somewhere safe. It needs `CINOMNI_SECRET_KEY` to be set; the setup checklist says so
  when it is not.
- Read [Backup and restore](../administration/backup-and-restore.md). Cinomni backs up its database
  every day and can check each backup for you; your media files are yours to back up.
- Past the first week, **Console → Activity** lists who changed what.
- If people will reach Cinomni from outside the server, read
  [Networking and reverse proxies](../administration/networking.md) first.

## Adding household members

Create each member under **Console → Users → Add user** and give them the password. Anyone can later
change it under **Your account**. If a member forgets theirs, **Reset password** on the same page gives
a temporary one; they choose their own at the next sign-in. See
[Users and access](../administration/users-and-access.md#recovering-an-account).
