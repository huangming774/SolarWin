using System.Collections.ObjectModel;

namespace SolarWin.Helpers;

/// <summary>
/// Reconcile already materialized feed rows by identity. Each yielded index
/// represents one collection notification and a safe place to check the UI budget.
/// </summary>
internal static class PostWindowDiff
{
    /// <summary>
    /// Runs a full in-place reconciliation pass synchronously without yielding between steps.
    /// </summary>
    internal static void ApplyImmediate<T>(ObservableCollection<T> items, IReadOnlyList<T> next,
        Func<T, Guid> id) where T : class
    {
        foreach (var _ in Apply(items, next, id))
        {
        }
    }

    internal static IEnumerable<int> Apply<T>(ObservableCollection<T> items, IReadOnlyList<T> next,
        Func<T, Guid> id) where T : class
    {
        var wanted = new HashSet<Guid>(next.Count);
        foreach (var row in next)
        {
            var key = id(row);
            if (key != Guid.Empty) wanted.Add(key);
        }

        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (wanted.Contains(id(items[i]))) continue;
            items.RemoveAt(i);
            yield return i;
        }

        for (var i = 0; i < next.Count; i++)
        {
            var row = next[i];
            var key = id(row);
            if (i < items.Count && ReferenceEquals(items[i], row)) continue;
            var index = i;
            if (key != Guid.Empty)
            {
                while (index < items.Count && id(items[index]) != key) index++;
            }
            if (key == Guid.Empty || index == items.Count)
            {
                items.Insert(i, row);
                yield return i;
                continue;
            }
            if (index != i)
            {
                items.Move(index, i);
                yield return i;
            }
            if (!ReferenceEquals(items[i], row))
            {
                items[i] = row;
                yield return i;
            }
        }

        // A previous offset page may have overlapped a newer page.
        while (items.Count > next.Count)
        {
            items.RemoveAt(items.Count - 1);
            yield return items.Count;
        }
    }
}
