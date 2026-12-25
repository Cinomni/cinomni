import type { SetupStep } from '@/api/types'

/**
 * The words the administration cards use for the codes the server sends. A code is a contract and
 * never shown raw; a code this client has not learned yet falls back to a plain sentence that says
 * so, rather than to an invented diagnosis.
 */

export const SETUP_STEP_TEXT: Record<string, { title: string; hint: string }> = {
  storage: {
    title: 'Storage is writable and has room',
    hint: 'The library and download folders must exist, accept writes and have free space.',
  },
  secrets: {
    title: 'Secrets can be stored',
    hint: 'Add a master key to the .env file of the installation, so that passwords and API keys can be kept encrypted.',
  },
  metadata: {
    title: 'Films and series can be identified',
    hint: 'Titles, posters and episode lists come from a metadata provider with a key.',
  },
  backups: {
    title: 'Backups are being taken',
    hint: 'Take a backup and check it, then copy the folder off this machine.',
  },
  second_factor: {
    title: 'An administrator uses two-step sign-in',
    hint: 'Protect the account that can change everything.',
  },
  adoption: {
    title: 'Your media is in the library',
    hint: 'Add the folders where you already keep films and series, or add a title to fetch.',
  },
  sources: {
    title: 'An indexer is connected',
    hint: 'Indexers are where releases are found.',
  },
  engine: {
    title: 'The download engine is ready',
    hint: 'The torrent sidecar must be installed and its egress decided.',
  },
  profile: {
    title: 'A quality profile exists',
    hint: 'A profile says which releases are good enough.',
  },
  subtitles: {
    title: 'Subtitle languages are chosen',
    hint: 'Pick the languages to look for.',
  },
}

export const SETUP_REASON_TEXT: Record<string, string> = {
  'storage.below_floor': 'A storage folder is below its free-space floor. Free some space or lower the floor in Settings.',
  'storage.would_not_fit': 'A storage folder has too little room left.',
  'storage.missing': 'A storage folder does not exist. Create it, or fix the path in the container mounts.',
  'storage.unreadable': 'The free space of a storage folder could not be read.',
  'storage.not_writable': 'A storage folder does not accept writes. Give the account the application runs as write access to it.',
  'import.library_conflict':
    'The configured library shares its folder with a library folder that Cinomni only reads, so nothing is written there. Library folders says which one.',
  'import.library_not_recognised':
    'The library folder is not the one Cinomni has been using, so nothing is written there. Mount its disk, or confirm the folder under Library folders.',
  'import.library_unavailable': 'The library folder cannot be reached or written to. Check that its disk is mounted.',
  'settings.secrets_unavailable': 'This server has no master key, so passwords and API keys cannot be stored. Add one to its .env file, as the installation guide describes, and restart.',
  'metadata.no_provider': 'No metadata provider is usable yet. Add a TMDB or TheTVDB key in Settings.',
  'metadata.series_only': 'Series are identified without a key. Films need a TMDB or TheTVDB key: add one in Settings.',
  'backup.disabled': 'Backups are switched off. Turn them on in Settings.',
  'backup.none_yet': 'No backup has been taken yet. Use Back up now.',
  'backup.check_failed': 'The newest backup failed its check. See the backup card for what to do.',
  'backup.set_missing': 'The files of the newest backup are not in the backup folder. See the backup card for what to do.',
  'backup.folder_unreadable': 'The backup folder could not be read.',
  'backup.history_unavailable': 'The record of backups could not be read.',
  'account.no_second_factor': 'No administrator has two-step sign-in. Turn it on in your account.',
  'library.empty': 'The library has no files yet.',
  'library.scanning': 'A folder is being scanned. Its files show up as they are recognised.',
  'library.awaiting_review': 'Files were found and wait for you to check them and add them to the library.',
  'discovery.no_indexer': 'No indexer is enabled.',
  'decision.no_profile': 'There is no quality profile.',
  'subtitles.no_language': 'No subtitle language is chosen.',
  'downloads.not_configured': 'The download engine is not installed in this installation.',
  'downloads.not_used': 'Nothing here uses the download engine.',
  'downloads.egress_not_configured': 'How torrent traffic leaves this machine has not been decided.',
  'downloads.egress_unverified': 'Torrent egress is not verified yet. See the egress card below.',
}

export function setupReasonText(step: SetupStep): string {
  if (step.reason === null) return ''
  const known = SETUP_REASON_TEXT[step.reason]
  if (known) return known
  if (step.reason.startsWith('backup.')) return 'The last backup failed. See the backup card for what to do.'
  return 'This is not set up yet.'
}

export const BACKUP_REASON_TEXT: Record<string, string> = {
  'backup.root_unwritable': 'The backup folder cannot be written.',
  'backup.folder_not_recognized': 'The backup folder holds none of the backups made here.',
  'backup.write_failed': 'The backup could not be written.',
  'backup.storage_low': 'The backup volume is too full.',
  'backup.folder_in_library': 'The backup folder is in a library folder that Cinomni only reads.',
  'backup.tool_missing': 'The database dump tool is not installed.',
  'backup.tool_failed': 'The database dump tool failed.',
  'backup.dump_failed': 'The database dump failed.',
  'backup.timed_out': 'The backup took longer than its limit.',
  'backup.interrupted': 'The application stopped during the backup.',
  'backup.corrupt': 'The set does not match its manifest.',
  'backup.manifest_unreadable': 'The set has no readable manifest.',
  'backup.set_unreadable': 'The files of the set could not be read.',
  'backup.set_missing': 'The files of the newest backup are not in the backup folder.',
  'backup.folder_unreadable': 'The backup folder could not be read.',
  'backup.history_unavailable': 'The record of backups and checks could not be read.',
  'backup.failed': 'The backup failed.',
}

export function backupReasonText(code: string | null): string {
  if (!code) return 'Not checked'
  return BACKUP_REASON_TEXT[code] ?? 'The backup did not finish.'
}

/** What the readiness checks mean and what to do when one is not healthy. Names come from the Host. */
export const CHECK_ADVICE: Record<string, { label: string; cause: string; next: string }> = {
  postgres: {
    label: 'Database',
    cause: 'The database does not answer.',
    next: 'Check that the postgres container is running and that the password in .env matches.',
  },
  sidecar: {
    label: 'Torrent sidecar',
    cause: 'The download engine does not answer, so downloads wait.',
    next: 'Start the torrent-sidecar container, or run the playback-only overlay if you do not download.',
  },
  'library-storage': {
    label: 'Library storage',
    cause: 'The library folder is missing, unreadable or low on space.',
    next: 'See the storage card below.',
  },
  'transcode-storage': {
    label: 'Transcode storage',
    cause: 'The transcode folder is missing, unreadable or low on space.',
    next: 'See the storage card below.',
  },
  'staging-storage': {
    label: 'Download storage',
    cause: 'The download folder is missing, unreadable or low on space.',
    next: 'See the storage card below.',
  },
  'prepared-storage': {
    label: 'Prepared copies storage',
    cause: 'The folder of prepared copies is missing, unreadable or low on space.',
    next: 'See the storage card below.',
  },
  'backup-storage': {
    label: 'Backup storage',
    cause: 'The backup folder is missing, unreadable or low on space.',
    next: 'See the storage card below and the backup card.',
  },
}

export function checkLabel(name: string): string {
  return CHECK_ADVICE[name]?.label ?? name
}

export const AUDIT_ACTION_TEXT: Record<string, string> = {
  'account.created': 'Account created',
  'account.disabled': 'Account disabled',
  'account.enabled': 'Account enabled',
  'account.password_changed': 'Password changed',
  'account.password_reset': 'Password reset by an administrator',
  'account.two_factor_reset': 'Two-step sign-in reset by an administrator',
  'account.signed_out_everywhere': 'Signed out everywhere by an administrator',
  'account.other_sessions_ended': 'Other sessions signed out',
  'account.permissions_changed': 'Permissions changed',
  'account.role_changed': 'Role changed',
  'account.two_factor_enabled': 'Two-step sign-in turned on',
  'account.two_factor_disabled': 'Two-step sign-in turned off',
  'account.two_factor_enrollment_started': 'Two-step sign-in enrolment started',
  'setup.completed': 'First administrator created',
  'setup.step_skipped': 'Setup step left for later',
  'setup.step_restored': 'Setup step taken up again',
  'backup.created': 'Backup taken',
  'backup.folder_accepted': 'New or emptied backup folder accepted',
  'library.confirmed': 'Library folder confirmed',
  'library.files_kept': 'Files of a removed title left in place',
  'backup.deferred': 'Backup asked for while another was running',
  'backup.verified': 'Backup checked',
  'storage.recycle_purged': 'Recycle folder emptied',
  'indexer.added': 'Indexer added',
  'indexer.installed': 'Indexer installed from the catalog',
  'indexer.deleted': 'Indexer deleted',
  'indexer.enabled': 'Indexer enabled',
  'indexer.disabled': 'Indexer disabled',
  'indexer.credential_set': 'Indexer credential set',
  'indexer.credential_cleared': 'Indexer credential cleared',
  'setting.changed': 'Setting changed',
  'setting.cleared': 'Setting reset to its default',
  'channel.added': 'Channel added',
  'channel.deleted': 'Channel deleted',
  'channel.enabled': 'Channel enabled',
  'channel.disabled': 'Channel disabled',
  'acquisition.goal_retried': 'Goal retried',
  'acquisition.attempt_cancelled': 'Download attempt called off',
  'decision.exclusion_lifted': 'Release let back in',
  'import.retried': 'Import retried',
  'import.rematched': 'Import files matched by hand',
  'import.discarded': 'Import discarded',
  'operations.command_retried': 'Background task retried',
  'collection.access_granted': 'Collection access granted',
  'collection.access_revoked': 'Collection access revoked',
  'collection.access_mode_changed': 'Collection access mode changed',
}

/** A known action reads as a sentence; an unknown one reads as its code, which is still honest. */
export function auditActionText(action: string): string {
  return AUDIT_ACTION_TEXT[action] ?? action
}
