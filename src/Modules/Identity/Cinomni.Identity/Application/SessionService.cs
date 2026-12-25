using Cinomni.Identity.Contracts;
using Cinomni.Identity.Persistence;
using Cinomni.Identity.Security;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Identity.Application;

/// <summary>An opaque bearer token and when it expires. The token is shown to the client once.</summary>
public sealed record IssuedToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>Issues, validates and revokes session tokens.</summary>
public interface ISessionService
{
    /// <param name="label">What <see cref="SessionLabels.From"/> made of the user agent, or null when there is none.</param>
    Task<IssuedToken> IssueAsync(UserId userId, string? label = null, CancellationToken cancellationToken = default);

    Task<Result<AuthenticatedUser>> ValidateAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>Revokes the session for the token. Returns false if it was unknown or already revoked.</summary>
    Task<bool> RevokeAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>The account's live sessions, newest activity first, with the one presenting <paramref name="currentToken"/> marked.</summary>
    Task<IReadOnlyList<SessionInfo>> ListAsync(UserId userId, string currentToken, CancellationToken cancellationToken = default);

    /// <summary>Ends one of the account's own sessions. False when it is not theirs or already over — the same answer for both.</summary>
    Task<bool> RevokeOneAsync(UserId userId, Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Ends every session of the account except the one presenting <paramref name="currentToken"/>; returns how many.</summary>
    Task<int> RevokeOthersAsync(UserId userId, string currentToken, CancellationToken cancellationToken = default);
}

/// <summary>A live session as its owner sees it: when it began, when it was last used and where from.</summary>
public sealed record SessionInfo(
    Guid Id,
    string Label,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt,
    DateTimeOffset ExpiresAt,
    bool IsCurrent);

public sealed class SessionService(IdentityDbContext dbContext, ITokenFactory tokenFactory) : ISessionService
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// How stale the recorded activity may get before a request rewrites it. Every authenticated request
    /// used to write the row, and so did each realtime revalidation; a minute is as fine as the list
    /// of sessions ever shows.
    /// </summary>
    private static readonly TimeSpan ActivityGranularity = TimeSpan.FromMinutes(1);

    private static readonly Error InvalidToken = new("identity.invalid_token", "The session token is invalid.");
    private static readonly Error ExpiredToken = new("identity.token_expired", "The session token has expired.");

    public async Task<IssuedToken> IssueAsync(UserId userId, string? label = null, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var (token, tokenHash) = tokenFactory.Create();

        dbContext.Sessions.Add(new Session
        {
            Id = Uuid7.New(),
            UserId = userId.Value,
            TokenHash = tokenHash,
            Label = label is { Length: > SessionLabels.MaximumLength } ? label[..SessionLabels.MaximumLength] : label,
            CreatedAt = now,
            ExpiresAt = now + SessionLifetime,
            LastActivityAt = now,
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        return new IssuedToken(token, now + SessionLifetime);
    }

    public async Task<Result<AuthenticatedUser>> ValidateAsync(string token, CancellationToken cancellationToken = default)
    {
        var tokenHash = tokenFactory.Hash(token);
        var session = await dbContext.Sessions.SingleOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);

        if (session is null || session.RevokedAt is not null)
        {
            return Result<AuthenticatedUser>.Failure(InvalidToken);
        }

        var now = DateTimeOffset.UtcNow;
        if (session.ExpiresAt <= now)
        {
            return Result<AuthenticatedUser>.Failure(ExpiredToken);
        }

        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == session.UserId, cancellationToken);
        if (user is null || user.IsDisabled)
        {
            return Result<AuthenticatedUser>.Failure(InvalidToken);
        }

        if (now - session.LastActivityAt >= ActivityGranularity)
        {
            session.LastActivityAt = now;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return Result<AuthenticatedUser>.Success(
            new AuthenticatedUser(new UserId(user.Id), user.Username, user.Role, user.Permissions, user.MustChangePassword));
    }

    public async Task<bool> RevokeAsync(string token, CancellationToken cancellationToken = default)
    {
        var tokenHash = tokenFactory.Hash(token);
        var session = await dbContext.Sessions.SingleOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);

        if (session is null || session.RevokedAt is not null)
        {
            return false;
        }

        session.RevokedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<SessionInfo>> ListAsync(
        UserId userId, string currentToken, CancellationToken cancellationToken = default)
    {
        var currentHash = tokenFactory.Hash(currentToken);
        var now = DateTimeOffset.UtcNow;
        var rows = await dbContext.Sessions
            .AsNoTracking()
            .Where(s => s.UserId == userId.Value && s.RevokedAt == null && s.ExpiresAt > now)
            .OrderByDescending(s => s.LastActivityAt)
            .ToListAsync(cancellationToken);

        return rows
            .Select(s => new SessionInfo(
                s.Id, s.Label ?? "Unknown device", s.CreatedAt, s.LastActivityAt, s.ExpiresAt, s.TokenHash == currentHash))
            .ToList();
    }

    public async Task<bool> RevokeOneAsync(UserId userId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        // One conditional update: a session that is not the caller's, or is over, matches nothing.
        var changed = await dbContext.Sessions
            .Where(s => s.Id == sessionId && s.UserId == userId.Value && s.RevokedAt == null && s.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, now), cancellationToken);
        return changed > 0;
    }

    public async Task<int> RevokeOthersAsync(UserId userId, string currentToken, CancellationToken cancellationToken = default)
    {
        var currentHash = tokenFactory.Hash(currentToken);
        var now = DateTimeOffset.UtcNow;
        return await dbContext.Sessions
            .Where(s => s.UserId == userId.Value && s.RevokedAt == null && s.TokenHash != currentHash)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, now), cancellationToken);
    }
}
