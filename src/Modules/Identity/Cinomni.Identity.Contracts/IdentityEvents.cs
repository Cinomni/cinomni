using Cinomni.Kernel.Messaging;

namespace Cinomni.Identity.Contracts;

/// <summary>Stable registered names of the Identity events other modules consume.</summary>
public static class IdentityContractEventNames
{
    public const string AccountAccessRevoked = "identity.account-access-revoked";
}

/// <summary>
/// An account lost what it was signed in with: it was disabled, or an administrator reset its password
/// or second factor, or signed it out everywhere. Every session of the account is already revoked when
/// this is published; modules that hold something running on the account's behalf (a playback session,
/// a transcode) end it. The reason is a stable word and never carries credential material.
/// </summary>
public sealed record AccountAccessRevoked(Guid UserId, string Reason) : DomainEvent
{
    // One revocation is one occurrence; the event's own timestamp keeps two in a row distinct.
    public override string IdempotencyKey => $"account-access-revoked:{UserId}:{OccurredAt:O}";
}
