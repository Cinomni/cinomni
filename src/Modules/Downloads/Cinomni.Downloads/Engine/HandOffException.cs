using System.Net;
using System.Net.Sockets;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Grpc.Core;

namespace Cinomni.Downloads.Engine;

/// <summary>
/// A release that could not be handed to the engine, thrown where the cause is still known: the fetch of
/// the indexer's link, or a torrent the engine refuses. Everything else that fails there keeps its own
/// type and is judged by <see cref="HandOffFailures"/>.
/// </summary>
public sealed class HandOffException(Failure failure, Exception? inner = null)
    : Exception(inner is null ? failure.Reason : $"{failure.Reason} {inner.Message}", inner)
{
    public Failure Failure { get; } = failure;
}

/// <summary>
/// Whose fault it was that a release never became a download. The sentences are fixed: the underlying
/// error can quote the indexer's link, which carries the account's key.
/// </summary>
public static class HandOffFailures
{
    public static readonly Failure NotStarted = new(
        "The release could not be handed to the download engine.",
        FailureClass.Environment,
        DownloadFailureCodes.NotStarted);

    public static readonly Failure EngineUnavailable = new(
        "The download engine did not answer.", FailureClass.Environment, DownloadFailureCodes.EngineUnavailable);

    public static readonly Failure LinkUnusable = new(
        "The indexer's link no longer leads to this release, or to a file the download engine accepts.",
        FailureClass.Release,
        DownloadFailureCodes.LinkUnusable);

    public static readonly Failure IndexerUnavailable = new(
        "The indexer did not serve the release file.", FailureClass.Provider, DownloadFailureCodes.IndexerUnavailable);

    public static readonly Failure HeldElsewhere = new(
        "The download client already has this torrent and Cinomni did not add it, so it is left alone. "
        + "To let Cinomni download this release, remove the torrent from the client first.",
        FailureClass.Release,
        DownloadFailureCodes.HeldElsewhere);

    /// <summary>What a failed add says about the release, the indexer or this installation.</summary>
    public static Failure Of(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            HandOffException known => known.Failure,
            NetworkHoldException held => new Failure(
                $"Downloads are held because torrent traffic is not verifiably leaving through the tunnel ({held.Reason}).",
                FailureClass.Environment,
                DownloadFailureCodes.NetworkHeld),
            StorageHoldException held => new Failure(
                StorageHoldException.CodeOf(held.Reason) == DownloadFailureCodes.StorageUnavailable
                    ? "The staging folder is not there; downloads wait for it."
                    : "Downloads wait for free space in the staging folder.",
                FailureClass.Environment,
                StorageHoldException.CodeOf(held.Reason)),
            RpcException answered => OfSidecar(answered.Status),
            HttpRequestException or SocketException or TimeoutException or OperationCanceledException => EngineUnavailable,
            _ => NotStarted,
        };
    }

    /// <summary>
    /// What a failed fetch of an indexer's link says. Only an answer about this very link condemns the
    /// release; a refusal to serve anything — signed out, over the limit, broken, unreachable — is the
    /// indexer's trouble and passes.
    /// </summary>
    public static Failure OfLink(Exception exception) => exception switch
    {
        HandOffException known => known.Failure,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.BadRequest } =>
            LinkUnusable,
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => LinkUnusable,
        // What TorrentLinkFetch throws for a link that leads nowhere it may follow.
        InvalidOperationException => LinkUnusable,
        _ => IndexerUnavailable,
    };

    /// <summary>
    /// As <see cref="OfLink"/>, for a file Discovery fetches with the member's session: everything but a
    /// link that is gone is about the session, the quota or the site.
    /// </summary>
    public static Failure OfSignedInIndexer(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone }
            ? LinkUnusable
            : IndexerUnavailable;

    private static Failure OfSidecar(Status status)
    {
        if (EngineErrors.IsAboutStorage(status.Detail))
        {
            return new Failure(
                "The download engine could not write to the staging folder.",
                FailureClass.Environment,
                DownloadFailureCodes.StorageError);
        }

        return status.StatusCode switch
        {
            // Refused as an argument, or thrown while reading it: the file or the magnet is not a torrent.
            StatusCode.InvalidArgument or StatusCode.Unknown => LinkUnusable,
            _ => EngineUnavailable,
        };
    }
}
