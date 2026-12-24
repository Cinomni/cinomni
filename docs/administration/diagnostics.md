# Diagnostics and the activity log

## The diagnostic export

When you ask for help, attach a diagnostic export: **Console → System → Diagnostics → Export
diagnostics**. It opens a window that lists what the report holds and what it never holds, shows the
whole file, and only then offers **Download**. Nothing is saved or sent until you press it, and Cinomni
never sends it anywhere itself.

The report is built from a fixed list of facts, so something new added elsewhere in Cinomni cannot slip into
it:

- the version, uptime and the result of each readiness check;
- free and used bytes of each storage place, by name;
- backup status: counts, ages, whether the newest backup was only taken, was checked, failed its check or is
  missing, and the last failure's code. Something that could not be read is reported as unknown, not as zero;
- queue depth, failed commands grouped by type with their error codes, and when each scheduled job last
  ran;
- which settings exist, where each comes from (default, database or environment) and whether it is set,
  and never the value;
- hardware acceleration flags, the egress mode, whether anything needs the download engine, and counts of
  accounts, indexers, channels, profiles and library files.

It never holds a password, key or token, a folder path, a host name or address, a user name, an e-mail
address, an indexer URL or a media title. A failure's free-form text is replaced by its code. The report is
also available as `GET /api/operations/diagnostics` to administrators.

## The activity log

**Console → Activity** lists, newest first, who changed what: accounts (created, role, permissions,
disabled, password and two-step changes), the first administrator, settings, indexers, notification
channels, credentials (that one was set or cleared, never its value), collection access, setup decisions,
backups and their checks, and recycle cleanups. A line has when, who, what it was done to, the outcome and a
short note. Setting changes come from the settings history, so one list covers both.

The log is kept for a year by default (Settings → Operations, **Activity log retention**) and then trimmed.
It never holds a secret: a secret setting shows only a fingerprint. Administrators can read it; the same
list is `GET /api/operations/audit`.
