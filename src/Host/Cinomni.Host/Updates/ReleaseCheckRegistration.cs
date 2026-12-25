using Cinomni.Host.SystemInfo;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Operations;
using Cinomni.Operations.Settings;

namespace Cinomni.Host.Updates;

/// <summary>Checks for new releases if that is on and due. Parameterless and scheduled.</summary>
public sealed record CheckForReleasesCommand : ICommand;

/// <summary>
/// Always succeeds. A check that failed has its reason and its own next time in the database; failing the
/// command as well would have the queue retry it at its own pace and list a missing connection as a
/// background task that needs a person.
/// </summary>
internal sealed class CheckForReleasesCommandHandler(ReleaseCheck check) : ICommandHandler<CheckForReleasesCommand>
{
    public async Task<Result> HandleAsync(CheckForReleasesCommand command, CancellationToken cancellationToken = default)
    {
        await check.RunAsync(scheduled: true, cancellationToken);
        return Result.Success();
    }
}

internal static class ReleaseCheckRegistration
{
    public const string JobName = "host.check-for-releases";

    /// <summary>
    /// How often the job looks whether a check is due, and so how soon one follows turning it on. It is not
    /// how often GitHub is asked: that is <see cref="ReleaseCheck.Cadence"/>.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public static IServiceCollection AddReleaseCheck(this IServiceCollection services)
    {
        services.AddSettingDefinition(ReleaseCheckSettingDefinitions.Channel);
        services.AddLiveOptions(ReleaseCheckOptions.Bind);

        services
            .AddHttpClient(GitHubReleaseFeed.ClientName, GitHubReleaseFeed.Configure)
            .ConfigurePrimaryHttpMessageHandler(GitHubReleaseFeed.CreateHandler);
        services.AddSingleton(BuildInfo.Current);
        services.AddScoped<IReleaseFeed, GitHubReleaseFeed>();
        services.AddScoped<ReleaseCheck>();

        services.AddCommand<CheckForReleasesCommand>(JobName);
        services.AddScoped<ICommandHandler<CheckForReleasesCommand>, CheckForReleasesCommandHandler>();
        services.AddScheduledJob<CheckForReleasesCommand>(JobName, JobName, Interval);
        return services;
    }
}
