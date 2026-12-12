using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class MlsPendingInboxTests
{
    [Fact]
    public void SelectsTargetGroupInSequenceAndIgnoresOtherBlockedGroups()
    {
        var inbox = new MlsPendingInbox();
        var first = Envelope("target", 5);
        var second = Envelope("target", 8);
        var other = Envelope("other", 1);
        inbox.Replace([second, other, first], pageSize: 10, inbox.CaptureIds());

        inbox.BlockedGroups.Add("other");
        Assert.Same(first, inbox.Next("target"));
        inbox.Acknowledge(first.Id);
        Assert.Same(second, inbox.Next());
    }

    [Fact]
    public void RefreshDoesNotRestoreAnEnvelopeAcknowledgedWhileRequestWasInFlight()
    {
        var inbox = new MlsPendingInbox();
        var delivered = Envelope("group", 1);
        var waiting = Envelope("group", 2);
        inbox.Replace([delivered, waiting], pageSize: 2, inbox.CaptureIds());

        var before = inbox.CaptureIds();
        inbox.Acknowledge(delivered.Id);
        Assert.True(inbox.WasFull);
        Assert.True(inbox.CanAdvance);
        inbox.Replace([delivered, waiting], pageSize: 2, before);
        Assert.Same(waiting, inbox.Next());
        Assert.True(inbox.CanAdvance);

        inbox.Replace([delivered, waiting], pageSize: 2, inbox.CaptureIds());
        Assert.Same(waiting, inbox.Next());
        Assert.False(inbox.CanAdvance);

        inbox.Replace([waiting], pageSize: 2, inbox.CaptureIds());
        Assert.False(inbox.WasFull);
    }

    [Fact]
    public void DuplicateTrackingDistinguishesNewCiphertextAndStaysBounded()
    {
        var seen = new BoundedMlsSet<(Guid Id, string CiphertextHash)>(2);
        var id = Guid.NewGuid();
        var original = (id, "original");
        var edited = (id, "edited");
        seen.Add(original);
        seen.Add(original);
        Assert.False(seen.Contains(edited));

        seen.Add(edited);
        Assert.True(seen.Contains(original));
        seen.Add((Guid.NewGuid(), "third"));
        Assert.False(seen.Contains(original));
        Assert.True(seen.Contains(edited));
    }

    private static SnE2eeEnvelope Envelope(string groupId, long sequence) =>
        new() { Id = Guid.NewGuid(), GroupId = groupId, Sequence = sequence };
}
