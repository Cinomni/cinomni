using Cinomni.Downloads.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The command that drops a goal's transfers gained members after it shipped. A row the previous version
/// queued is still in the table when this one starts, and means what it always meant: every claim of the
/// goal, finished or not.
/// </summary>
public sealed class GoalReleaseWireCompatibilityTests
{
    private const string IntentId = "0198b0a1-0000-7000-8000-000000000003";

    private readonly MessageSerializer _serializer = new();

    [Fact]
    public void A_remove_goal_downloads_row_from_before_claims_were_released_one_by_one_still_deserializes()
    {
        var payload = $$"""{ "intentId": "{{IntentId}}", "deleteFiles": true }""";

        var restored = (RemoveGoalDownloadsCommand)_serializer.Deserialize(payload, typeof(RemoveGoalDownloadsCommand));

        Assert.Equal(Guid.Parse(IntentId), restored.IntentId);
        Assert.True(restored.DeleteFiles);
        Assert.Null(restored.AttemptId);
        Assert.False(restored.InFlightOnly);
    }
}
