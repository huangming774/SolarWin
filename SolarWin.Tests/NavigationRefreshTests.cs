using System.Collections.ObjectModel;
using System.Collections.Specialized;
using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class NavigationRefreshTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void OnlySuccessfulLoadsPostponeAutomaticRefresh()
    {
        var clock = new Clock();
        var interval = TimeSpan.FromMinutes(1);
        var refresh = new NavigationRefresh(interval, clock);
        Assert.True(refresh.IsDue);
        clock.Ticks += interval.Ticks;
        Assert.True(refresh.IsDue);
        refresh.MarkLoaded();
        Assert.False(refresh.IsDue);
        clock.Ticks += interval.Ticks - 1;
        Assert.False(refresh.IsDue);
        clock.Ticks++;
        Assert.True(refresh.IsDue);
    }

    [Fact]
    public void ExplicitRefreshRestartsIntervalAndChangingScopeInvalidatesIt()
    {
        var clock = new Clock();
        var refresh = new NavigationRefresh(TimeSpan.FromMinutes(1), clock);
        refresh.MarkLoaded();
        clock.Ticks += TimeSpan.FromSeconds(40).Ticks;
        refresh.MarkLoaded();
        clock.Ticks += TimeSpan.FromSeconds(40).Ticks;
        Assert.False(refresh.IsDue);
        refresh.Invalidate();
        Assert.True(refresh.IsDue);
    }

    private sealed record Row(int Id, string Text);

    [Fact]
    public void RepeatedPagePreservesRowsWithoutAnyChangeNotification()
    {
        var original = new Row(1, "文件夹");
        ObservableCollection<Row> rows = [original];
        rows.CollectionChanged += (_, _) => Assert.Fail("Unchanged results must not touch the list.");
        ListReconciliation.Apply(rows, [original with { }], r => r.Id, (a, b) => a == b);
        Assert.Same(original, Assert.Single(rows));
    }

    [Fact]
    public void RemovingTheFirstRowDoesNotMoveTheRemainingRows()
    {
        ObservableCollection<Row> rows = [new Row(1, "删除"), new Row(2, "保留"), new Row(3, "保留")];
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, change) => changes.Add(change.Action);
        var remaining = rows.Skip(1).ToArray();
        ListReconciliation.Apply(rows, remaining, r => r.Id, (a, b) => a == b);
        Assert.Equal(NotifyCollectionChangedAction.Remove, Assert.Single(changes));
        Assert.Equal(remaining, rows);
    }

    [Fact]
    public void RefreshMovesExistingRowsAndChangesOnlyNewOrEditedContent()
    {
        var first = new Row(1, "已读");
        var other = new Row(3, "保留");
        ObservableCollection<Row> rows = [first, new Row(2, "删除"), other, new Row(4, "未读")];
        var incoming = new Row[] { new(5, "新增"), other with { }, first with { }, new(4, "已读") };
        rows.CollectionChanged += (_, change) => Assert.NotEqual(NotifyCollectionChangedAction.Reset, change.Action);
        ListReconciliation.Apply(rows, incoming, r => r.Id, (a, b) => a == b);
        Assert.Equal(incoming, rows);
        Assert.Same(other, rows[1]);
        Assert.Same(first, rows[2]);
        ListReconciliation.Apply(rows, [], r => r.Id, (a, b) => a == b);
        Assert.Empty(rows);
    }
}
