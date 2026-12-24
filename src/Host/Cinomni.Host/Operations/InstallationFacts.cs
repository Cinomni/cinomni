using Cinomni.Decision.Contracts;
using Cinomni.Discovery.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Library.Contracts;
using Cinomni.Notifications.Contracts;

namespace Cinomni.Host.Operations;

/// <summary>What an installation holds, counted. Numbers only: no name, address or title is read into it.</summary>
/// <param name="Accounts">Every account.</param>
/// <param name="DisabledAccounts">Accounts that cannot sign in.</param>
/// <param name="Administrators">Active administrators.</param>
/// <param name="AdministratorsWithSecondFactor">Active administrators who turned the second factor on.</param>
/// <param name="Indexers">Configured indexers.</param>
/// <param name="EnabledIndexers">Indexers that are on.</param>
/// <param name="Channels">Notification channels.</param>
/// <param name="Profiles">Quality profiles.</param>
/// <param name="LibraryAssets">Media files the library knows, as of the last count.</param>
internal sealed record InstallationCounts(
    int Accounts,
    int DisabledAccounts,
    int Administrators,
    int AdministratorsWithSecondFactor,
    int Indexers,
    int EnabledIndexers,
    int Channels,
    int Profiles,
    int LibraryAssets);

/// <summary>
/// Reads the counts from the modules' published contracts. The library count is the one that can be
/// large, so it comes from a cache that is refreshed rarely; everything else is a short list.
/// </summary>
internal sealed class InstallationFacts(
    IUserProvisioning users,
    ITwoFactorService twoFactor,
    IIndexerAdministration indexers,
    INotificationChannels channels,
    IProfileQuery profiles,
    LibraryAssetCount library)
{
    public async Task<InstallationCounts> ReadAsync(CancellationToken cancellationToken)
    {
        var accounts = await users.ListAsync(cancellationToken);
        var activeAdministrators = accounts.Where(a => a.IsAdministrator && !a.IsDisabled).ToList();

        var withSecondFactor = 0;
        foreach (var administrator in activeAdministrators)
        {
            if (await twoFactor.IsEnabledAsync(administrator.Id, cancellationToken))
            {
                withSecondFactor++;
            }
        }

        var indexerList = await indexers.ListIndexersAsync(cancellationToken);

        return new InstallationCounts(
            accounts.Count,
            accounts.Count(a => a.IsDisabled),
            activeAdministrators.Count,
            withSecondFactor,
            indexerList.Count,
            indexerList.Count(i => i.Enabled),
            (await channels.ListAsync(cancellationToken)).Count,
            (await profiles.ListProfilesAsync(cancellationToken)).Count,
            await library.ReadAsync(cancellationToken));
    }
}

/// <summary>
/// How many assets the library holds, remembered for a while. The only way to count them through the
/// library's contract is to list them, which is not something to do on every poll of a status page.
/// A library that has some keeps the answer for minutes; an empty one is asked again soon, so the first
/// import shows up without waiting.
/// </summary>
internal sealed class LibraryAssetCount(IServiceScopeFactory scopes, TimeProvider clock)
{
    private static readonly TimeSpan KeepWhenPresent = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepWhenEmpty = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (int Count, DateTimeOffset At)? _last;

    public async Task<int> ReadAsync(CancellationToken cancellationToken)
    {
        if (Fresh() is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Fresh() is { } again)
            {
                return again;
            }

            await using var scope = scopes.CreateAsyncScope();
            var assets = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().ListAsync(cancellationToken);
            _last = (assets.Count, clock.GetUtcNow());
            return assets.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int? Fresh() => _last is { } last
        && clock.GetUtcNow() - last.At < (last.Count > 0 ? KeepWhenPresent : KeepWhenEmpty)
            ? last.Count
            : null;
}
