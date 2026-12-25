namespace Cinomni.Operations.Persistence;

/// <summary>What the last check of a backup set found.</summary>
public static class BackupVerificationOutcome
{
    /// <summary>The manifest was read and the dump hashes to what it records.</summary>
    public const string Verified = "Verified";

    /// <summary>The check found the set unusable; <see cref="BackupVerification.Reason"/> says why.</summary>
    public const string Failed = "Failed";
}

/// <summary>
/// The result of the last time a backup set was verified, and who asked. One row per set, replaced by the
/// next check: "when was this last proven good" is the question, and a history of it is not.
/// </summary>
public sealed class BackupVerification
{
    /// <summary>The set's name, which is its UTC stamp.</summary>
    public required string Stamp { get; init; }

    public DateTimeOffset VerifiedAt { get; set; }

    /// <summary>The account that asked for the check; null when the installation did.</summary>
    public Guid? VerifiedBy { get; set; }

    /// <summary>One of <see cref="BackupVerificationOutcome"/>.</summary>
    public required string Outcome { get; set; }

    /// <summary>The error code of a failed check; never a message, and never set on success.</summary>
    public string? Reason { get; set; }
}
