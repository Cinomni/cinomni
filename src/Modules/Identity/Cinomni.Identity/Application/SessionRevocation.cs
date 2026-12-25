using Cinomni.Identity.Contracts;
using Cinomni.Identity.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Identity.Application;

/// <summary>
/// Ends sessions of an account. Used wherever what protects the account changes — its password, its
/// second factor, its being disabled — because a session opened under the old protection should not
/// outlive it. Only marks the rows; the caller's unit of work commits them.
/// </summary>
internal static class SessionRevocation
{
    public static async Task RevokeOtherSessionsAsync(
        this IdentityDbContext dbContext,
        UserId userId,
        string currentTokenHash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var others = await dbContext.Sessions
            .Where(s => s.UserId == userId.Value && s.RevokedAt == null && s.TokenHash != currentTokenHash)
            .ToListAsync(cancellationToken);
        foreach (var session in others)
        {
            session.RevokedAt = now;
        }
    }

    /// <summary>Every session, the caller's own included: the account is being closed to whoever holds one.</summary>
    public static async Task RevokeAllSessionsAsync(
        this IdentityDbContext dbContext,
        UserId userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var live = await dbContext.Sessions
            .Where(s => s.UserId == userId.Value && s.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var session in live)
        {
            session.RevokedAt = now;
        }
    }

    /// <summary>
    /// A sign-in that got past the old credential and is waiting for its second step was earned with
    /// something that no longer holds, so it does not get to finish.
    /// </summary>
    public static async Task SpendPendingChallengesAsync(
        this IdentityDbContext dbContext,
        UserId userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pending = await dbContext.LoginChallenges
            .Where(c => c.UserId == userId.Value && c.ConsumedAt == null && c.ExpiresAt > now)
            .ToListAsync(cancellationToken);
        foreach (var challenge in pending)
        {
            challenge.ConsumedAt = now;
        }
    }
}
