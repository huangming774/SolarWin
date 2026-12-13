using System.Collections.Specialized;
using System.Text.Json;
using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class ScrollingPerformanceTests
{
    [Fact]
    public void PrependAndTrimSendIndexedChangesAndRetainVisibleItem()
    {
        var anchor = new object();
        var rows = new RangeObservableCollection<object> { anchor, new(), new() };
        var changes = new List<NotifyCollectionChangedEventArgs>();
        rows.CollectionChanged += (_, e) => changes.Add(e);
        rows.InsertRange(0, [new(), new()]);
        rows.RemoveRange(3, 2);

        Assert.Same(anchor, rows[2]);
        Assert.Equal([0, 1], changes.Where(c => c.Action == NotifyCollectionChangedAction.Add).Select(c => c.NewStartingIndex));
        Assert.Equal([4, 3], changes.Where(c => c.Action == NotifyCollectionChangedAction.Remove).Select(c => c.OldStartingIndex));
        Assert.Equal(4, changes.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => rows.RemoveRange(2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => rows.InsertRange(-1, []));
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void ReplacingASnapshotOfTheSameCollectionRaisesOneReset()
    {
        var rows = new RangeObservableCollection<int> { 1, 2, 3 };
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        rows.ReplaceAll(rows.Skip(1));
        Assert.Equal([2, 3], rows);
        Assert.Equal([NotifyCollectionChangedAction.Reset], changes);
    }

    [Fact]
    public async Task AppendMaintainsABoundedWindowInOrderWithoutResetting()
    {
        var rows = new RangeObservableCollection<int>();
        rows.AddRange(Enumerable.Range(0, 120));
        rows.CollectionChanged += (_, e) =>
        {
            Assert.NotEqual(NotifyCollectionChangedAction.Reset, e.Action);
            Assert.True(rows.Count <= 120);
        };
        await rows.AppendWindowAsync(Enumerable.Range(120, 48), 120, CancellationToken.None);
        Assert.Equal(Enumerable.Range(48, 120), rows);
    }

    [Fact]
    public async Task CancellationStopsAppendingAtTheNextBatch()
    {
        using var stop = new CancellationTokenSource();
        var rows = new RangeObservableCollection<int>();
        rows.CollectionChanged += (_, _) => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rows.AppendWindowAsync(Enumerable.Range(0, 48), 120, stop.Token));
        Assert.InRange(rows.Count, 1, 8);
        Assert.Equal(Enumerable.Range(0, rows.Count), rows);
    }

    [Fact]
    public void ImageBoxesPreferActualDimensionsThenMetadataThenFallback()
    {
        var meta = new Dictionary<string, JsonElement>
        {
            ["width"] = JsonSerializer.SerializeToElement("1080"),
            ["height"] = JsonSerializer.SerializeToElement(1920),
        };
        Assert.Equal(4d / 3d, MediaAspectRatio.Resolve(800, 600, meta, 1.5));
        Assert.Equal(9d / 16d, MediaAspectRatio.Resolve(0, null, meta, 1.5));
        Assert.Equal(1.5, MediaAspectRatio.Resolve(null, -1, null, 1.5));
        Assert.Equal(3, MediaAspectRatio.Resolve(12000, 100, null, 1.5));
        Assert.Equal(0.5, MediaAspectRatio.Resolve(100, 12000, null, 1.5));
    }

    [Fact]
    public void CodeHighlightsKeepOffsetsAndLimitWorkForLongMessages()
    {
        const string code = "var n = 42; \"中文\" // 123";
        var spans = CodeHighlighting.Tokenize(code, CancellationToken.None);
        Assert.Equal(["var", "42", "\"中文\"", "// 123"], spans.Select(s => code.Substring(s.Start, s.Length)));
        Assert.Equal(CodeHighlighting.Kind.Comment, spans[^1].Color);
        Assert.Equal(1200, CodeHighlighting.Tokenize(string.Concat(Enumerable.Repeat("var ", 1600)), CancellationToken.None).Count);
        Assert.Empty(CodeHighlighting.Tokenize(new string('a', 24001), CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => CodeHighlighting.Tokenize(code, new CancellationToken(true)));
    }
}
