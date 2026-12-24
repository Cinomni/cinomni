using System.Reflection;
using System.Text.RegularExpressions;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The structural half of content access. Two read models exist for the same data: an unscoped one that
/// answers for the system (event and command handlers, which have no person to answer for) and a scoped
/// twin that answers for a viewer. Nothing stops a future endpoint from binding the wrong one and quietly
/// serving everything to everyone — except this, which reads the handler signatures the Host actually maps.
/// <para>
/// The alternative, a <c>Viewer.System</c> value, would put a typed administrator bypass within reach of
/// every call site, guarded by nothing but grep. This is the guard instead.
/// </para>
/// </summary>
public sealed class ScopedReadModelTests
{
    /// <summary>Read models with no viewer. An endpoint always has one, so it must bind the scoped twin.</summary>
    private static readonly string[] Unscoped = ["ICatalogQuery", "ILibraryQuery", "ISubtitleQuery"];

    [Fact]
    public void No_endpoint_binds_an_unscoped_read_model()
    {
        var offenders = ApiAuthorizationTests.Surface()
            .Where(route => route.Handler?.GetParameters()
                .Any(parameter => Unscoped.Contains(parameter.ParameterType.Name)) == true)
            .Select(route => route.Key)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"These endpoints bind a read model that answers for nobody:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_composed_host_can_resolve_the_content_access_authority()
    {
        // Registered by Catalog and nowhere else, with no permissive fallback: a Host that forgot to
        // compose Catalog must fail here rather than serve every work to every account.
        var (services, _) = ApiAuthorizationTests.Compose();

        using var scope = services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IContentAccess>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ICatalogBrowse>());
    }

    /// <summary>
    /// Route parameters that name something a viewer may not be allowed to see: a work, an episode, a
    /// file or a playback session (which belongs to a work).
    /// </summary>
    private static readonly string[] WorkLinkedParameters = ["id", "workId", "assetId", "episodeId", "sessionId"];

    /// <summary>
    /// Routes that take such an id and are still fine without asking who may see the work, each with
    /// the reason. Everything else has to be answered through something that knows the viewer.
    /// </summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["DELETE /api/identity/sessions/{id}"] =
            "The id is one of the caller's own sign-ins; the service matches it to the caller and nothing else.",
        ["DELETE /api/playback/history/{assetId}"] =
            "Deletes the caller's own history row; the row is keyed by (account, asset) and reveals nothing about the asset.",
    };

    [Fact]
    public void Every_route_that_takes_a_work_linked_id_answers_through_something_that_knows_the_viewer()
    {
        var offenders = ApiAuthorizationTests.Surface()
            .Where(route => !route.RequiresAdministrator
                && route.Handler is not null
                && TakesWorkLinkedId(route.Key)
                && !Exempt.ContainsKey(route.Key)
                && !route.Handler.GetParameters().Any(parameter => KnowsTheViewer(parameter.ParameterType)))
            .Select(route => route.Key)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These routes take a work, episode, file or session id and bind nothing that applies the viewer's "
            + $"access (IContentAccess or a read model whose methods take a Viewer). Hidden must read as missing:{Environment.NewLine}"
            + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void The_exemptions_describe_routes_that_exist_and_still_need_one()
    {
        var routes = ApiAuthorizationTests.Surface().ToDictionary(route => route.Key, StringComparer.Ordinal);
        foreach (var key in Exempt.Keys)
        {
            Assert.True(routes.TryGetValue(key, out var route), $"{key} is no longer mapped; remove it from the exemptions");
            Assert.False(route!.RequiresAdministrator, $"{key} is operator-only and needs no exemption");
            Assert.True(TakesWorkLinkedId(key), $"{key} takes no work-linked id and needs no exemption");
        }
    }

    /// <summary>
    /// The viewing contracts that answer for one account. A method that takes only a bare user id answers
    /// from that account's own rows without asking whether the title is still theirs to see, which is how
    /// the progress reads once leaked. The few that may, and why.
    /// </summary>
    private static readonly Dictionary<string, string> BareUserIdMethods = new(StringComparer.Ordinal)
    {
        ["IPlaybackSessionCommands.RemoveFromHistoryAsync"] = "Deletes the caller's own rows; nothing is read back.",
        ["IPlaybackSessionCommands.SaveSettingsAsync"] = "The caller's own preferences; no title is involved.",
        ["IPlaybackSessionCommands.StopPlaybackAsync"] = "Ends the caller's own session; always allowed, it releases a stream.",
        ["IPlaybackQuery.GetSettingsAsync"] = "The caller's own preferences; no title is involved.",
    };

    [Fact]
    public void The_viewing_contracts_read_per_viewer_and_only_the_listed_methods_take_a_bare_user_id()
    {
        var found = new[] { typeof(Cinomni.Playback.Contracts.IPlaybackQuery), typeof(Cinomni.Playback.Contracts.IPlaybackSessionCommands) }
            .SelectMany(type => type.GetMethods()
                .Where(method => method.GetParameters().Any(p => p.ParameterType == typeof(Guid) && p.Name == "userId"))
                .Select(method => $"{type.Name}.{method.Name}"))
            .ToList();

        Assert.Empty(found.Except(BareUserIdMethods.Keys));
        Assert.Empty(BareUserIdMethods.Keys.Except(found));
    }

    private static bool TakesWorkLinkedId(string routeKey) =>
        Regex.Matches(routeKey, @"\{(?<name>[A-Za-z]+)\}")
            .Any(match => WorkLinkedParameters.Contains(match.Groups["name"].Value, StringComparer.Ordinal));

    /// <summary>
    /// The content-access authority itself, or a type that is only ever asked on behalf of a viewer: a
    /// public method of it takes a <see cref="Viewer"/>.
    /// </summary>
    private static bool KnowsTheViewer(Type type) =>
        type == typeof(IContentAccess)
        || type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Any(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(Viewer)));
}
