using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SolarWin.Helpers;

/// <summary>
/// Replaces full snapshots in one pass and preserves indexed changes for paged lists.
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Replace entire contents with one Reset notification.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        // Evaluate projections before clearing, including projections of this collection.
        var snapshot = items.ToArray();
        Items.Clear();
        foreach (var item in snapshot) Items.Add(item);
        RaiseReset();
    }

    // WinUI ListView consumes indexed, single-item changes. Reset is reserved for replacing
    // the whole data set; prepending history must leave the visible containers attached.
    public void AddRange(IEnumerable<T> items) => InsertRange(Count, items);

    /// <summary>Materialize cards in small slices, leaving the UI available between batches.</summary>
    public async Task AppendWindowAsync(IEnumerable<T> source, int capacity, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        token.ThrowIfCancellationRequested();
        var batchSize = Math.Min(capacity, 8);
        using var iterator = source.GetEnumerator();
        var batch = new List<T>(batchSize);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            batch.Clear();
            while (batch.Count < batchSize && iterator.MoveNext()) batch.Add(iterator.Current);
            if (batch.Count == 0) return;
            var excess = Count + batch.Count - capacity;
            if (excess > 0) RemoveRange(0, excess);
            foreach (var item in batch) Add(item);
            if (batch.Count < batchSize) return;
            await Task.Yield();
        }
    }

    public void InsertRange(int index, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if ((uint)index > (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        foreach (var item in items.ToArray()) Insert(index++, item);
    }

    public void RemoveRange(int index, int count)
    {
        if ((uint)index > (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        if ((uint)count > (uint)(Count - index)) throw new ArgumentOutOfRangeException(nameof(count));
        // Remove from the end so earlier visible indices stay stable for as long as possible.
        for (var i = index + count - 1; i >= index; --i) RemoveAt(i);
    }

    private void RaiseReset()
    {
        base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        base.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        base.OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
