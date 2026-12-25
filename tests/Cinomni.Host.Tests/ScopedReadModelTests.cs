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
    /// Routes that take an id (any Guid in the path, whatever it is called, since a new route's parameter name
    /// is not something a guard can rely on) and are still fine without asking who may see the work, each with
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
                && TakesAnId(route)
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
            Assert.True(TakesAnId(route), $"{key} takes no id and needs no exemption");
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
        ["IPlaybackSessionCommands.EndStreamAsync"] = "Ends the caller's own session; always allowed, it releases a stream.",
        ["IPlaybackQuery.GetHeldStreamsAsync"] =
            "The caller's own open streams, by id and without a title: one whose title was hidden since still holds a slot they may free.",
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

    /// <summary>
    /// Methods of a viewer-aware contract that take an id and no <see cref="Viewer"/>, and why that is safe.
    /// A route that binds such a contract instead of <see cref="IContentAccess"/> passes the check above, so a
    /// new method taking only an id would let it call the unscoped one by mistake.
    /// </summary>
    private static readonly Dictionary<string, string> IdMethodsWithoutViewer = new(StringComparer.Ordinal)
    {
        ["IPlaybackSessionCommands.RemoveFromHistoryAsync"] = "Deletes the caller's own rows; nothing is read back.",
        ["IPlaybackSessionCommands.SaveSettingsAsync"] = "The caller's own preferences; no title is involved.",
        ["IPlaybackSessionCommands.StopPlaybackAsync"] = "Ends the caller's own session; always allowed, it releases a stream.",
        ["IPlaybackSessionCommands.EndStreamAsync"] = "Ends the caller's own session; always allowed, it releases a stream.",
        ["IPlaybackQuery.GetHeldStreamsAsync"] =
            "The caller's own open streams, by id and without a title: one whose title was hidden since still holds a slot they may free.",
        ["IPlaybackQuery.GetSettingsAsync"] = "The caller's own preferences; no title is involved.",
        ["ISessionService.IssueAsync"] = "Identity's own sign-ins, keyed by the caller's account.",
        ["ISessionService.ListAsync"] = "Identity's own sign-ins, keyed by the caller's account.",
        ["ISessionService.RevokeOneAsync"] = "Identity's own sign-ins, matched to the caller's account.",
        ["ISessionService.RevokeOthersAsync"] = "Identity's own sign-ins, matched to the caller's account.",
    };

    [Fact]
    public void A_viewer_aware_contract_a_route_relies_on_has_no_unlisted_method_that_takes_only_an_id()
    {
        var types = ApiAuthorizationTests.Surface()
            .Where(route => !route.RequiresAdministrator && route.Handler is not null && TakesAnId(route))
            .Select(route => route.Handler!.GetParameters().Select(parameter => parameter.ParameterType).ToList())
            // A route that also binds IContentAccess asks the question itself; the check is for those that do not.
            .Where(bound => !bound.Contains(typeof(IContentAccess)))
            .SelectMany(bound => bound)
            .Where(type => KnowsTheViewer(type) && type.Namespace?.StartsWith("Cinomni", StringComparison.Ordinal) == true)
            .Distinct()
            .ToList();

        var offenders = types
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(Guid) || parameter.ParameterType.Name.EndsWith("Id", StringComparison.Ordinal))
                    && method.GetParameters().All(parameter => parameter.ParameterType != typeof(Viewer)))
                .Select(method => $"{type.Name}.{method.Name}"))
            .Where(name => !IdMethodsWithoutViewer.ContainsKey(name))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These methods of a contract that routes rely on for the viewer's access take an id and no Viewer. Give them a "
            + $"Viewer, or list them with the reason:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    /// <summary>A path placeholder the handler binds to a <see cref="Guid"/>, under whatever name.</summary>
    private static bool TakesAnId(ApiAuthorizationTests.Route route)
    {
        var placeholders = Regex.Matches(route.Key, @"\{(?<name>[A-Za-z]+)(:[^}]*)?\}")
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);
        return route.Handler?.GetParameters()
            .Any(parameter => parameter.Name is { } name && placeholders.Contains(name) && parameter.ParameterType == typeof(Guid)) == true;
    }

    /// <summary>
    /// The content-access authority itself, or a type that is only ever asked on behalf of a viewer: a
    /// public method of it takes a <see cref="Viewer"/>.
    /// </summary>
    private static bool KnowsTheViewer(Type type) =>
        type == typeof(IContentAccess)
        || type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Any(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(Viewer)));
}
