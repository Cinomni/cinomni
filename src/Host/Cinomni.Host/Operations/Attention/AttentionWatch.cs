using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Notifications.Contracts;
using Cinomni.Operations;

namespace Cinomni.Host.Operations.Attention;

/// <summary>Looks at what needs a person and keeps the administrators' inbox in step with it. Parameterless and scheduled.</summary>
public sealed record WatchAttentionCommand : ICommand;

internal static class AttentionWatchNames
{
    public const string Command = "host.watch-attention";
    public const string Job = "host.watch-attention";
}

/// <summary>
/// One notification per condition, raised once however long it lasts and cleared when it is gone. Reading
/// and notifying are two modules' business, so the Host, which sees both, joins them; neither knows of the
/// other. A read that fails changes nothing: what it could not see is not cleared.
/// </summary>
internal sealed class WatchAttentionCommandHandler(AttentionReader reader, IAttentionNotices notices)
    : ICommandHandler<WatchAttentionCommand>
{
    public async Task<Result> HandleAsync(WatchAttentionCommand command, CancellationToken cancellationToken = default)
    {
        var items = await reader.ReadAsync(cancellationToken);
        await notices.SyncAsync(
            items.Select(i => new AttentionNotice(
                i.Key, i.Severity, i.Title, $"{i.Cause} {i.Next}".Trim())).ToList(),
            cancellationToken);
        return Result.Success();
    }
}

internal static class AttentionRegistration
{
    /// <summary>How often the watch looks. A condition is told about within this, and cleared within this once gone.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddAttention(this IServiceCollection services)
    {
        services.AddScoped<AttentionReader>();
        services.AddCommand<WatchAttentionCommand>(AttentionWatchNames.Command);
        services.AddScoped<ICommandHandler<WatchAttentionCommand>, WatchAttentionCommandHandler>();
        services.AddScheduledJob<WatchAttentionCommand>(AttentionWatchNames.Job, AttentionWatchNames.Command, Interval);
        return services;
    }
}
