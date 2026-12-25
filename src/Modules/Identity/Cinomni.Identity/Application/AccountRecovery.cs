using System.Security.Cryptography;
using Cinomni.Identity.Contracts;
using Cinomni.Identity.Persistence;
using Cinomni.Identity.Security;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Identity.Application;

/// <summary>What the recovery of one account did, for the caller to audit without knowing how it was done.</summary>
public sealed record RecoveryOutcome(string Username, bool IsAdministrator);

/// <summary>What happened (<c>PasswordReset</c>, <c>TwoFactorReset</c> or <c>BothReset</c>) and when.</summary>
public sealed record RecoveryNotice(string Kind, DateTimeOffset At);

/// <summary>
/// Getting a member back into an account they cannot open, done by somebody who can: an administrator
/// over HTTP, or the operator at a shell for the last administrator. Every operation ends all of the
/// account's sessions and pending sign-ins, makes the member choose a password of their own before
/// anything else, and leaves a notice for their next sign-in.
/// </summary>
public interface IAccountRecovery
{
    /// <summary>
    /// Puts a temporary password on the account. When <paramref name="temporaryPassword"/> is null one is
    /// generated; the one in force is returned, and it is the only time it can be read. The activity log
    /// entry is written in the same transaction as the change, so neither exists without the other.
    /// </summary>
    Task<Result<string>> ResetPasswordAsync(
        UserId target, UserId? actor, string? temporaryPassword, string? auditDetail = null, CancellationToken cancellationToken = default);

    /// <summary>Removes the second factor and its recovery codes.</summary>
    Task<Result> ResetTwoFactorAsync(UserId target, UserId? actor, string? auditDetail = null, CancellationToken cancellationToken = default);

    /// <summary>Ends every session of the account, including the playback running on them.</summary>
    Task<Result> SignOutEverywhereAsync(UserId target, UserId? actor, string? auditDetail = null, CancellationToken cancellationToken = default);

    /// <summary>What was done to the account that its member has not yet answered, or null.</summary>
    Task<RecoveryNotice?> GetNoticeAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>Finds an account by the name it signs in with, for the command line.</summary>
    Task<UserId?> FindAsync(string username, CancellationToken cancellationToken = default);
}

public sealed class AccountRecovery(
    IdentityDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    IAdminAudit audit,
    IPasswordHasher passwordHasher,
    TimeProvider clock)
    : IAccountRecovery
{
    public const string PasswordResetNotice = "PasswordReset";
    public const string TwoFactorResetNotice = "TwoFactorReset";

    /// <summary>Both happened before the member answered: one notice has to say both.</summary>
    public const string BothResetNotice = "BothReset";

    // Without the letters and digits that read alike (0/O, 1/l/I), since somebody reads this out loud.
    private const string TemporaryAlphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private const int TemporaryLength = 16;

    private static readonly Error NotFound = new("identity.user_not_found", "No such account.");

    private static readonly Error OnSelf = new(
        "identity.recovery_on_self",
        "Recovery is for somebody else's account. Use your own account page to change your password or sign out.");

    private static readonly Error NotEnrolled = new(
        "identity.two_factor_not_enrolled", "Two-step sign-in is not set up for this account.");

    public async Task<RecoveryNotice?> GetNoticeAsync(UserId userId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == userId.Value && u.RecoveryNotice != null)
            .Select(u => new { u.RecoveryNotice, u.RecoveryNoticeAt })
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : new RecoveryNotice(row.RecoveryNotice!, row.RecoveryNoticeAt ?? DateTimeOffset.UtcNow);
    }

    public async Task<UserId?> FindAsync(string username, CancellationToken cancellationToken = default)
    {
        var normalized = Usernames.Normalize(username);
        var id = await dbContext.Users.AsNoTracking()
            .Where(u => u.Username == normalized)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return id is { } found ? new UserId(found) : null;
    }

    public async Task<Result<string>> ResetPasswordAsync(
        UserId target, UserId? actor, string? temporaryPassword, string? auditDetail = null, CancellationToken cancellationToken = default)
    {
        if (actor == target)
        {
            return Result<string>.Failure(OnSelf);
        }

        var password = temporaryPassword ?? GeneratePassword();
        if (CredentialLimits.RefusePassword(password) is { } refused)
        {
            return Result<string>.Failure(refused);
        }

        // Hashing holds 19 MiB for a moment; it happens before the transaction opens, not inside it.
        var hash = passwordHasher.Hash(password);

        var applied = await ApplyAsync(
            target,
            PasswordResetNotice,
            "password_reset",
            "account.password_reset",
            actor,
            auditDetail,
            user =>
            {
                user.PasswordHash = hash;
                return true;
            },
            cancellationToken);
        return applied ? Result<string>.Success(password) : Result<string>.Failure(NotFound);
    }

    public async Task<Result> ResetTwoFactorAsync(UserId target, UserId? actor, string? auditDetail = null, CancellationToken cancellationToken = default)
    {
        if (actor == target)
        {
            return Result.Failure(OnSelf);
        }

        var enrolled = false;
        var applied = await ApplyAsync(
            target,
            TwoFactorResetNotice,
            "two_factor_reset",
            "account.two_factor_reset",
            actor,
            auditDetail,
            user =>
            {
                // A secret never confirmed is an abandoned enrollment: clearing it is still worth doing.
                enrolled = user.TwoFactorEnabled || user.TotpSecretCipher is not null;
                if (enrolled)
                {
                    user.ClearTwoFactor();
                }

                return enrolled;
            },
            cancellationToken,
            beforeSave: async token =>
                dbContext.RecoveryCodes.RemoveRange(
                    await dbContext.RecoveryCodes.Where(c => c.UserId == target.Value).ToListAsync(token)));

        if (!applied)
        {
            return Result.Failure(NotFound);
        }

        return enrolled ? Result.Success() : Result.Failure(NotEnrolled);
    }

    public async Task<Result> SignOutEverywhereAsync(UserId target, UserId? actor, string? auditDetail = null, CancellationToken cancellationToken = default)
    {
        if (actor == target)
        {
            return Result.Failure(OnSelf);
        }

        var found = false;
        await unitOfWork.ExecuteAsync(async token =>
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == target.Value, token);
            if (user is null)
            {
                return;
            }

            found = true;
            var now = clock.GetUtcNow();
            await dbContext.RevokeAllSessionsAsync(target, now, token);
            await dbContext.SpendPendingChallengesAsync(target, now, token);
            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(new AccountAccessRevoked(target.Value, "signed_out"), token);
            await audit.RecordAsync(
                new AdminAuditEntry(actor?.Value, "account.signed_out_everywhere", "user", target.ToString(), Detail: auditDetail), token);
        }, cancellationToken);

        return found ? Result.Success() : Result.Failure(NotFound);
    }

    /// <summary>
    /// The shared transaction: the change, every session and pending sign-in ended, the notice and the
    /// forced change recorded, the activity log entry, and the event that tells Playback — committed together, or not at all.
    /// </summary>
    private async Task<bool> ApplyAsync(
        UserId target,
        string notice,
        string reason,
        string auditAction,
        UserId? actor,
        string? auditDetail,
        Func<User, bool> change,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSave = null)
    {
        var found = false;
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.ChangeTracker.Clear();
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == target.Value, token);
            if (user is null)
            {
                return;
            }

            found = true;
            if (!change(user))
            {
                return;
            }

            var now = clock.GetUtcNow();
            user.MustChangePassword = true;
            // A second recovery before the first was answered must not hide it: the member is told of both,
            // and of the first one's date.
            if (user.RecoveryNotice is null || user.RecoveryNotice == notice)
            {
                user.RecoveryNotice = notice;
                user.RecoveryNoticeAt = now;
            }
            else
            {
                user.RecoveryNotice = BothResetNotice;
                user.RecoveryNoticeAt ??= now;
            }

            if (beforeSave is not null)
            {
                await beforeSave(token);
            }

            await dbContext.RevokeAllSessionsAsync(target, now, token);
            await dbContext.SpendPendingChallengesAsync(target, now, token);
            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(new AccountAccessRevoked(target.Value, reason), token);
            await audit.RecordAsync(
                new AdminAuditEntry(actor?.Value, auditAction, "user", target.ToString(), Detail: auditDetail), token);
        }, cancellationToken);

        return found;
    }

    private static string GeneratePassword()
    {
        var chars = RandomNumberGenerator.GetItems<char>(TemporaryAlphabet, TemporaryLength);
        // Groups of four, because it is typed from a screen or read over the phone.
        return string.Join('-', Enumerable.Range(0, TemporaryLength / 4).Select(i => new string(chars, i * 4, 4)));
    }
}
