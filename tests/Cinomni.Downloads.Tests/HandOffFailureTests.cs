using System.Net;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Storage;
using Grpc.Core;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// Whose fault it was that a release did not become a download. Only an answer about the release itself
/// may rule it out; the indexer's bad day and this installation's own trouble pass.
/// </summary>
public sealed class HandOffFailureTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound, FailureClass.Release)]
    [InlineData(HttpStatusCode.Gone, FailureClass.Release)]
    [InlineData(HttpStatusCode.BadRequest, FailureClass.Release)]
    [InlineData(HttpStatusCode.Unauthorized, FailureClass.Provider)]
    [InlineData(HttpStatusCode.Forbidden, FailureClass.Provider)]
    [InlineData(HttpStatusCode.TooManyRequests, FailureClass.Provider)]
    [InlineData(HttpStatusCode.ServiceUnavailable, FailureClass.Provider)]
    [InlineData(null, FailureClass.Provider)]
    public void A_link_is_judged_by_what_the_indexer_answered(HttpStatusCode? status, FailureClass expected)
    {
        var failure = HandOffFailures.OfLink(new HttpRequestException("x", null, status));

        Assert.Equal(expected, failure.Class);
    }

    [Fact]
    public void A_link_that_leads_nowhere_it_may_follow_is_the_releases()
    {
        Assert.Equal(DownloadFailureCodes.LinkUnusable, HandOffFailures.OfLink(new InvalidOperationException("redirect")).Code);
        // The same exception from a session is not: it says that nobody could sign in.
        Assert.Equal(FailureClass.Provider, HandOffFailures.OfSignedInIndexer(new InvalidOperationException("sign in")).Class);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, "", FailureClass.Environment, DownloadFailureCodes.EngineUnavailable)]
    [InlineData(StatusCode.DeadlineExceeded, "", FailureClass.Environment, DownloadFailureCodes.EngineUnavailable)]
    [InlineData(StatusCode.Unauthenticated, "", FailureClass.Environment, DownloadFailureCodes.EngineUnavailable)]
    [InlineData(StatusCode.InvalidArgument, "torrent file too large", FailureClass.Release, DownloadFailureCodes.LinkUnusable)]
    [InlineData(StatusCode.Unknown, "Exception calling application: invalid bencoding", FailureClass.Release, DownloadFailureCodes.LinkUnusable)]
    [InlineData(StatusCode.Unknown, "Exception calling application: [Errno 28] No space left on device", FailureClass.Environment, DownloadFailureCodes.StorageError)]
    [InlineData(StatusCode.InvalidArgument, "save path is outside the sidecar's data root", FailureClass.Environment, DownloadFailureCodes.StorageError)]
    public void The_sidecar_is_judged_by_its_status_and_its_words(
        StatusCode status, string detail, FailureClass expectedClass, string expectedCode)
    {
        var failure = HandOffFailures.Of(new RpcException(new Status(status, detail)));

        Assert.Equal((expectedClass, expectedCode), (failure.Class, failure.Code));
    }

    [Fact]
    public void A_hold_names_what_holds()
    {
        Assert.Equal(DownloadFailureCodes.NetworkHeld, HandOffFailures.Of(NetworkHoldException.ForNewDownload("no-egress-route")).Code);
        Assert.Equal(DownloadFailureCodes.StorageLow, HandOffFailures.Of(StorageHoldException.ForNewDownload(StorageReasons.BelowFloor)).Code);
        Assert.Equal(DownloadFailureCodes.StorageUnavailable, HandOffFailures.Of(StorageHoldException.ForNewDownload(StorageReasons.Missing)).Code);
    }

    [Fact]
    public void What_nobody_recognises_is_never_blamed_on_the_release()
    {
        Assert.Equal(FailureClass.Environment, HandOffFailures.Of(new NotSupportedException()).Class);
        Assert.Equal(FailureClass.Environment, HandOffFailures.Of(new HttpRequestException("connection refused")).Class);
        Assert.Equal(FailureClass.Environment, HandOffFailures.Of(new TaskCanceledException()).Class);
    }

    [Theory]
    [InlineData("No space left on device", FailureClass.Environment)]
    [InlineData("Read-only file system", FailureClass.Environment)]
    [InlineData("qbittorrent-missing-files", FailureClass.Environment)]
    [InlineData("invalid torrent: hash mismatch", FailureClass.Release)]
    [InlineData("file too short", FailureClass.Release)]
    public void An_engine_error_about_the_disk_is_not_the_releases(string error, FailureClass expected) =>
        Assert.Equal(expected, EngineErrors.Classify(error).Class);
}
