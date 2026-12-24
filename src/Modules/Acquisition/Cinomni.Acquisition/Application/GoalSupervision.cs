using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Failures;

namespace Cinomni.Acquisition.Application;

/// <summary>What a look at one goal in progress concluded.</summary>
public abstract record GoalVerdict
{
    private GoalVerdict()
    {
    }

    /// <summary>Somebody is working on it, or will by itself.</summary>
    public sealed record Attended : GoalVerdict;

    /// <summary>Its download finished and the goal was never told.</summary>
    public sealed record Downloaded : GoalVerdict;

    /// <summary>Its content was registered and the goal was never told.</summary>
    public sealed record Imported(Guid? AssetId) : GoalVerdict;

    /// <summary>Its attempt is over, or nobody is working on it any more.</summary>
    public sealed record Over(Failure Failure) : GoalVerdict;
}

/// <summary>
/// Decides whether anybody is working on a goal that says it is downloading or importing. Pure: it
/// compares what the goal believes with what the modules doing the work answer.
/// </summary>
public static class GoalSupervision
{
    /// <summary>What a goal with nothing behind it fails with. Not the release's fault: it was never judged.</summary>
    public static readonly Failure DownloadVanished = new(
        "The download of this release no longer exists.",
        FailureClass.Environment,
        AcquisitionFailureCodes.DownloadVanished);

    public static readonly Failure ImportVanished = new(
        "The download finished and nothing imported it.",
        FailureClass.Environment,
        AcquisitionFailureCodes.ImportVanished);

    public static GoalVerdict Judge(IntentState state, AttemptDownload? download, DownloadImport? import)
    {
        switch (import?.Status)
        {
            case DownloadImportStatus.Completed:
                return new GoalVerdict.Imported(import.AssetId);
            case DownloadImportStatus.Failed:
                return new GoalVerdict.Over(import.Failure ?? ImportVanished);
            case DownloadImportStatus.Working:
                return state == IntentState.Importing ? new GoalVerdict.Attended() : new GoalVerdict.Downloaded();
        }

        return download?.Status switch
        {
            AttemptDownloadStatus.Waiting or AttemptDownloadStatus.Working => new GoalVerdict.Attended(),
            AttemptDownloadStatus.Failed => new GoalVerdict.Over(download.Failure ?? DownloadVanished),
            AttemptDownloadStatus.Completed => state == IntentState.Importing
                ? new GoalVerdict.Over(ImportVanished)
                : new GoalVerdict.Downloaded(),
            _ => new GoalVerdict.Over(state == IntentState.Importing ? ImportVanished : DownloadVanished),
        };
    }
}
