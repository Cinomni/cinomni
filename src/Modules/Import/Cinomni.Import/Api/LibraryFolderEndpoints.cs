using System.Security.Claims;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Import.Api;

/// <summary>
/// HTTP surface of the library folders: add a folder somebody already has, scan it, correct what its files
/// are believed to be, and let them into the library. Every request answers at once; scanning and adopting
/// go on in the background and their progress is read back from here.
/// <para>
/// File paths are relative to their folder. The folders' own absolute paths are shown because an
/// administrator typed them, and the whole group is the administrator's.
/// </para>
/// </summary>
public static class LibraryFolderEndpoints
{
    private sealed record AddRootRequest(string? Name, string? Path, bool AutoAdopt = false);

    private sealed record UpdateRootRequest(string? Name, bool? Enabled, bool? AutoAdopt);

    private sealed record FilesRequest(IReadOnlyList<Guid>? FileIds);

    /// <param name="FileIds">The files to add. Left out to add everything the scans of a folder matched.</param>
    private sealed record AdoptRequest(IReadOnlyList<Guid>? FileIds, Guid? RootId);

    private sealed record AssignRequest(
        IReadOnlyList<Guid>? FileIds,
        LibraryFileKind Kind = LibraryFileKind.Movie,
        Guid? WorkId = null,
        string? Provider = null,
        string? ExternalId = null,
        string? Title = null,
        int? Year = null,
        int? Season = null,
        IReadOnlyList<int>? Episodes = null,
        bool Adopt = false);

    public static IEndpointRouteBuilder MapLibraryFolderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/imports/library").RequireAuthorization(AuthorizationPolicies.Administrator);
        MapRoots(group);
        MapScans(group);
        MapFiles(group);
        return endpoints;
    }

    private static void MapRoots(RouteGroupBuilder group)
    {
        group.MapGet("/roots", async (LibraryFolderQuery query, CancellationToken cancellationToken) =>
            Results.Ok((await query.ListRootsAsync(cancellationToken)).Select(ToRootDto)));

        group.MapPost("/roots", async (
            AddRootRequest request, LibraryRootService roots, LibraryFolderQuery query, CancellationToken cancellationToken) =>
        {
            var added = await roots.AddAsync(request.Name, request.Path, request.AutoAdopt, cancellationToken);
            return added.IsFailure
                ? Failure(added.Error)
                : Results.Created(
                    $"/api/imports/library/roots/{added.Value.Id}",
                    ToRootDto((await query.GetRootAsync(added.Value.Id, cancellationToken))!));
        });

        group.MapGet("/roots/{id:guid}", async (Guid id, LibraryFolderQuery query, CancellationToken cancellationToken) =>
            await query.GetRootAsync(id, cancellationToken) is { } root
                ? Results.Ok(ToRootDto(root))
                : Failure(LibraryFolderErrors.RootNotFound));

        group.MapPatch("/roots/{id:guid}", async (
            Guid id, UpdateRootRequest request, LibraryRootService roots, LibraryFolderQuery query, CancellationToken cancellationToken) =>
        {
            var updated = await roots.UpdateAsync(id, request.Name, request.Enabled, request.AutoAdopt, cancellationToken);
            return updated.IsFailure ? Failure(updated.Error) : Results.Ok(ToRootDto((await query.GetRootAsync(id, cancellationToken))!));
        });

        // For when the library's folder is there and nothing in it says that it is the library.
        group.MapPost("/confirm", async (
            ClaimsPrincipal principal, LibraryRootService roots, LibraryFolderQuery query, CancellationToken cancellationToken) =>
        {
            var confirmed = await roots.ConfirmManagedAsync(Viewer.From(principal)?.UserId, cancellationToken);
            return confirmed.IsFailure
                ? Failure(confirmed.Error)
                : Results.Ok((await query.ListRootsAsync(cancellationToken)).Select(ToRootDto));
        });

        // Accepted: its files leave the library in batches. It never deletes one from the disk.
        group.MapDelete("/roots/{id:guid}", async (Guid id, LibraryRootService roots, CancellationToken cancellationToken) =>
        {
            var removed = await roots.RemoveAsync(id, cancellationToken);
            return removed.IsFailure ? Failure(removed.Error) : Results.Accepted();
        });

        group.MapGet("/suggestions", async (
            LibraryRootService roots, LibraryFolderOptions options, CancellationToken cancellationToken) =>
            Results.Ok(new
            {
                adoptionBase = options.AdoptionBase,
                folders = (await roots.SuggestAsync(cancellationToken)).Select(folder => new
                {
                    name = folder.Name,
                    path = folder.Path,
                    added = folder.Added,
                    problem = folder.Problem is { } problem ? new { error = problem.Code, message = problem.Message } : null,
                }),
            }));
    }

    private static void MapScans(RouteGroupBuilder group)
    {
        group.MapPost("/roots/{id:guid}/scans", async (
            Guid id, ClaimsPrincipal principal, LibraryScanService scans, CancellationToken cancellationToken) =>
            Accepted(await scans.RequestAsync(id, LibraryScanTrigger.Manual, Viewer.From(principal)?.UserId, cancellationToken)));

        group.MapGet("/roots/{id:guid}/scans", async (Guid id, LibraryFolderQuery query, CancellationToken cancellationToken) =>
            Results.Ok((await query.ListScansAsync(id, cancellationToken)).Select(ToScanDto)));

        group.MapGet("/scans/{id:guid}", async (Guid id, LibraryFolderQuery query, CancellationToken cancellationToken) =>
            await query.GetScanAsync(id, cancellationToken) is { } scan
                ? Results.Ok(ToScanDto(scan))
                : Failure(LibraryFolderErrors.ScanNotFound));

        // Every entry is counted and only the first names of each reason are kept, so both numbers are said.
        group.MapGet("/scans/{id:guid}/skipped", async (Guid id, LibraryFolderQuery query, CancellationToken cancellationToken) =>
            await query.GetScanAsync(id, cancellationToken) is { } scan
                ? Results.Ok(ToSkippedDto(scan, await query.ListSkippedAsync(id, cancellationToken)))
                : Failure(LibraryFolderErrors.ScanNotFound));

        group.MapPost("/scans/{id:guid}/cancel", async (Guid id, LibraryScanService scans, CancellationToken cancellationToken) =>
        {
            var cancelled = await scans.CancelAsync(id, cancellationToken);
            return cancelled.IsFailure ? Failure(cancelled.Error) : Results.Accepted();
        });

        // Answers with a new scan, which looks again and then marks what it does not find.
        group.MapPost("/scans/{id:guid}/confirm-missing", async (
            Guid id, ClaimsPrincipal principal, LibraryScanService scans, CancellationToken cancellationToken) =>
            Accepted(await scans.ConfirmMissingAsync(id, Viewer.From(principal)?.UserId, cancellationToken)));
    }

    private static void MapFiles(RouteGroupBuilder group)
    {
        group.MapGet("/files", async (
            Guid? rootId,
            LibraryFileState[]? state,
            string? q,
            int? offset,
            int? limit,
            LibraryFolderQuery query,
            CancellationToken cancellationToken) =>
        {
            var page = await query.PageFilesAsync(rootId, state ?? [], q, offset ?? 0, limit ?? 50, cancellationToken);
            var originals = await query.PathsOfAsync(
                [.. page.Items.Select(file => file.DuplicateOfId).OfType<Guid>().Distinct()], cancellationToken);
            return Results.Ok(new
            {
                items = page.Items.Select(file => ToFileDto(file, originals)),
                total = page.Total,
                offset = page.Offset,
                limit = page.Limit,
            });
        });

        group.MapPost("/files/adopt", async (AdoptRequest request, LibraryFileActions actions, CancellationToken cancellationToken) =>
            request is { FileIds: null, RootId: { } rootId }
                ? Done(await actions.AdoptMatchedAsync(rootId, cancellationToken))
                : Done(await actions.AdoptAsync(request.FileIds ?? [], cancellationToken)));

        group.MapPost("/files/assign", async (AssignRequest request, LibraryFileActions actions, CancellationToken cancellationToken) =>
            Done(await actions.AssignAsync(
                request.FileIds ?? [],
                new LibraryAssignment(
                    request.Kind, request.WorkId, request.Provider, request.ExternalId,
                    request.Title, request.Year, request.Season, request.Episodes),
                request.Adopt,
                cancellationToken)));

        group.MapPost("/files/ignore", async (FilesRequest request, LibraryFileActions actions, CancellationToken cancellationToken) =>
            Done(await actions.IgnoreAsync(request.FileIds ?? [], cancellationToken)));

        group.MapPost("/files/restore", async (FilesRequest request, LibraryFileActions actions, CancellationToken cancellationToken) =>
            Done(await actions.RestoreAsync(request.FileIds ?? [], cancellationToken)));

        group.MapPost("/files/match-again", async (FilesRequest request, LibraryFileActions actions, CancellationToken cancellationToken) =>
            Done(await actions.MatchAgainAsync(request.FileIds ?? [], cancellationToken)));

        group.MapPost("/files/{id:guid}/use-copy", async (Guid id, LibraryFileActions actions, CancellationToken cancellationToken) =>
            Done(await actions.UseCopyAsync(id, cancellationToken)));
    }

    // -- answers ----------------------------------------------------------------------------------

    private static IResult Accepted(Result<LibraryScan> scan) =>
        scan.IsFailure ? Failure(scan.Error) : Results.Accepted($"/api/imports/library/scans/{scan.Value.Id}", ToScanDto(scan.Value));

    /// <summary>
    /// Accepted rather than done: what was asked for is on record, and the worker carries it out. The
    /// files it was not applied to are named with the reason, because the others went ahead.
    /// </summary>
    private static IResult Done(Result<LibraryActionResult> result) =>
        result.IsFailure
            ? Failure(result.Error)
            : Results.Accepted(value: new
            {
                accepted = result.Value.Accepted,
                skipped = result.Value.Skipped.Select(file => new { fileId = file.FileId.ToString(), error = file.Code, message = file.Message }),
            });

    private static IResult Failure(Error error)
    {
        var body = new { error = error.Code, message = error.Message };
        return error.Code switch
        {
            _ when error == LibraryFolderErrors.RootNotFound
                || error == LibraryFolderErrors.ScanNotFound
                || error == LibraryFolderErrors.FileNotFound => Results.NotFound(body),
            _ when error == LibraryFolderErrors.ProviderUnavailable => Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ when error == LibraryFolderErrors.ScanActive
                || error == LibraryFolderErrors.ScanFinished
                || error == LibraryFolderErrors.NothingToConfirm
                || error == LibraryFolderErrors.ManagedRoot
                || error == LibraryFolderErrors.RootBeingRemoved
                || error == LibraryFolderErrors.FileBusy
                || error == LibraryFolderErrors.LibraryNotWritable
                || error.Code is ImportReasons.LibraryConflict or ImportReasons.LibraryUnavailable
                || error == LibraryFolderErrors.NotACopy => Results.Conflict(body),
            _ => Results.BadRequest(body),
        };
    }

    // -- projections ------------------------------------------------------------------------------

    private static object ToRootDto(LibraryRootOverview overview) => new
    {
        id = overview.Root.Id.ToString(),
        name = overview.Root.Name,
        path = overview.Root.Path,
        kind = overview.Root.Kind.ToString(),
        enabled = overview.Root.Enabled,
        autoAdopt = overview.Root.AutoAdopt,
        // Adopted folders are only ever read. Said here so that no client has to know the rule.
        readOnly = overview.Root.Kind == LibraryRootKind.Adopted,
        removing = overview.Root.RemovalRequestedAt is not null,
        // Why nothing is written to the library now. Its path is then the last good one, not the configured one.
        problem = overview.Problem is { } problem
            ? new { error = problem.Code, message = problem.Reason, canConfirm = problem.Code == ImportReasons.LibraryNotRecognised }
            : null,
        createdAt = overview.Root.CreatedAt,
        lastScan = overview.LastScan is null ? null : ToScanDto(overview.LastScan),
        counts = Enum.GetValues<LibraryFileState>().ToDictionary(
            state => char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..],
            state => overview.Counts.GetValueOrDefault(state)),
    };

    private static object ToScanDto(LibraryScan scan) => new
    {
        id = scan.Id.ToString(),
        rootId = scan.RootId.ToString(),
        trigger = scan.Trigger.ToString(),
        state = scan.State.ToString(),
        phase = scan.Phase.ToString(),
        cancelRequested = scan.CancelRequested,
        // Against the last scan of the folder. Null on a first one: how many files there are is what it
        // is finding out.
        expected = scan.Expected,
        seen = scan.Seen,
        added = scan.New,
        changed = scan.Changed,
        moved = scan.Moved,
        unchanged = scan.Unchanged,
        matched = scan.Matched,
        needsReview = scan.NeedsReview,
        duplicates = scan.Duplicates,
        skipped = scan.Skipped,
        links = scan.Links,
        missing = scan.Missing,
        failed = scan.Failed,
        adopted = scan.Adopted,
        missingUnconfirmed = scan.MissingUnconfirmed,
        reason = scan.Reason,
        detail = scan.Detail,
        createdAt = scan.CreatedAt,
        startedAt = scan.StartedAt,
        finishedAt = scan.FinishedAt,
    };

    private static object ToSkippedDto(LibraryScan scan, IReadOnlyList<LibraryScanSkip> skips) => new
    {
        total = scan.Skipped + scan.Links,
        namesPerReason = LibraryScanSkip.PathsKept,
        // False when part of the scan ran before the names were kept: the total then covers more than the reasons do.
        complete = skips.Sum(skip => skip.Total) == scan.Skipped + scan.Links,
        reasons = skips.Select(skip => new { reason = skip.Reason.ToString(), total = skip.Total, paths = skip.Paths }),
    };

    private static object ToFileDto(LibraryFile file, IReadOnlyDictionary<Guid, LibraryFileLocation> originals)
    {
        var video = file.ReadMediaInfo()?.Streams.FirstOrDefault(stream => stream.Kind == MediaStreamKind.Video);
        LibraryFileLocation? OriginalOf(LibraryFile copy) =>
            copy.DuplicateOfId is { } original ? originals.GetValueOrDefault(original) : null;
        return new
        {
            id = file.Id.ToString(),
            rootId = file.RootId.ToString(),
            path = file.RelativePath,
            size = file.Size,
            modifiedAt = file.ModifiedAt,
            state = file.State.ToString(),
            reason = file.Reason,
            detail = file.Detail,
            origin = file.Origin.ToString(),
            kind = file.Kind.ToString(),
            // What the name was read as, next to what it is believed to be.
            parsedTitle = file.ParsedTitle,
            parsedYear = file.ParsedYear,
            season = file.SeasonNumber,
            episodes = file.EpisodeNumbers,
            absoluteNumbers = file.AbsoluteNumbers,
            airDate = file.AirDate,
            edition = file.Edition,
            match = file.MatchTitle is null ? null : new
            {
                title = file.MatchTitle,
                year = file.MatchYear,
                provider = file.MatchProvider,
                externalId = file.MatchExternalId,
                workId = file.WorkId?.ToString(),
                source = file.MatchSource.ToString(),
                confidence = file.Confidence.ToString(),
                locked = file.MatchLocked,
            },
            candidates = file.ReadCandidates().Select(candidate => new
            {
                kind = candidate.Kind.ToString(),
                title = candidate.Title,
                year = candidate.Year,
                provider = candidate.Provider,
                externalId = candidate.ExternalId,
                workId = candidate.WorkId?.ToString(),
                overview = candidate.Overview,
                posterUrl = candidate.PosterUrl,
            }),
            duplicate = file.DuplicateKind is not { } duplicate ? null : new
            {
                kind = duplicate.ToString(),
                ofFileId = file.DuplicateOfId?.ToString(),
                ofPath = OriginalOf(file)?.RelativePath,
                ofRootId = OriginalOf(file)?.RootId.ToString(),
                ofFolder = OriginalOf(file)?.RootName,
            },
            video = video is null ? null : new { width = video.Width, height = video.Height, codec = video.Codec },
            durationSeconds = file.ReadMediaInfo()?.DurationSeconds,
            assetId = file.State == LibraryFileState.Registered ? file.AssetId.ToString() : null,
            firstSeenAt = file.FirstSeenAt,
            missingSince = file.MissingSince,
        };
    }
}
