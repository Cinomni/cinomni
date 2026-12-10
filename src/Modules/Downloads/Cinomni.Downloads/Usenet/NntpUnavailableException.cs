namespace Cinomni.Downloads.Usenet;

/// <summary>
/// The server could not be reached, did not answer in time, or dropped the session. Unlike a refusal
/// (a missing article, a rejected sign-in) another try can succeed, so a download waits it out.
/// </summary>
internal sealed class NntpUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The server answered that it does not have the article (<c>430</c>). Not a fault of the session:
/// the release has a hole, which par2 can fill when the release carries enough recovery data.
/// </summary>
internal sealed class NntpArticleMissingException(int code)
    : InvalidOperationException($"The Usenet server does not have the article ({code}).");
