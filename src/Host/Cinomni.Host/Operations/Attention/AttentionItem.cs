namespace Cinomni.Host.Operations.Attention;

/// <summary>What an administrator can do about an item: go to the place where it is dealt with, or ask for it to be retried right here.</summary>
/// <param name="Kind"><c>link</c> opens <paramref name="Target"/> in the console; <c>post</c> is an API call to make.</param>
/// <param name="Label">The button, as a person reads it.</param>
internal sealed record AttentionAction(string Kind, string Label, string Target);

/// <summary>
/// One thing that needs a person: what it is, why, since when, what happens next without anybody, and what to do.
/// Never carries a path, an address, a key or a user's name; titles of works are the only free text, and
/// administrators already see those.
/// </summary>
/// <param name="Key">Names this occurrence: the same while the condition lasts, new when it comes back.</param>
/// <param name="Kind">One of <see cref="AttentionKinds"/>.</param>
/// <param name="Severity">Error when something is stuck for good, Warning when it is waiting or degraded.</param>
/// <param name="Code">The stable name of the cause, when it has one.</param>
/// <param name="Next">What happens by itself next, in a sentence; says so plainly when nothing does.</param>
internal sealed record AttentionItem(
    string Key,
    string Kind,
    string Severity,
    string Title,
    string Cause,
    string? Code,
    DateTimeOffset? Since,
    string Next,
    DateTimeOffset? NextAt,
    AttentionAction? Action);

/// <summary>The kinds of item, as the console groups them. Part of the contract.</summary>
internal static class AttentionKinds
{
    public const string GoalExhausted = "goal_exhausted";
    public const string ImportNeedsPerson = "import_needs_person";
    public const string TransferStalled = "transfer_stalled";
    public const string IndexerDown = "indexer_down";
    public const string StoragePaused = "storage_paused";
    public const string LibraryConflict = "library_conflict";
    public const string BackupFailing = "backup_failing";
    public const string CommandFailed = "command_failed";
    public const string SettingWithoutEffect = "setting_without_effect";
}
