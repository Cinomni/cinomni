using Cinomni.Notifications.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Notifications.Tests;

/// <summary>A raise command queued before notices could carry their own words still means what it meant.</summary>
public sealed class AttentionWireCompatibilityTests
{
    private readonly MessageSerializer _serializer = new();

    [Fact]
    public void A_raise_notification_row_from_before_notices_had_a_title_still_deserializes()
    {
        const string Payload = """{ "kind": 3, "workId": null, "detail": "tmdb", "dedupKey": "provider-degraded:x" }""";

        var restored = (RaiseNotificationCommand)_serializer.Deserialize(Payload, typeof(RaiseNotificationCommand));

        Assert.Equal(NotificationKind.ProviderDegraded, restored.Kind);
        Assert.Equal("tmdb", restored.Detail);
        Assert.Null(restored.Title);
        Assert.Null(restored.Body);
        Assert.Null(restored.Severity);
    }
}
