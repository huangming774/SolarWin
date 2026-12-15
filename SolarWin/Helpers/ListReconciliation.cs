using System.Collections.ObjectModel;

namespace SolarWin.Helpers;

/// <summary>Update a bounded, ordered list while keeping unchanged rows and their containers.</summary>
internal static class ListReconciliation
{
    public static void Apply<T, TKey>(ObservableCollection<T> rows, IReadOnlyList<T> incoming,
        Func<T, TKey> key, Func<T, T, bool> unchanged)
    {
        if (rows.Count == 0 && rows is RangeObservableCollection<T> range)
        {
            if (incoming.Count > 0) range.ReplaceAll(incoming);
            return;
        }

        var comparer = EqualityComparer<TKey>.Default;
        var rowKeys = new List<TKey>(rows.Count);
        for (var i = 0; i < rows.Count; i++) rowKeys.Add(key(rows[i]));

        // Removing a leading item must not move every remaining list container.
        if (rows.Count > 0)
        {
            var retained = new HashSet<TKey>(incoming.Count, comparer);
            for (var i = 0; i < incoming.Count; i++) retained.Add(key(incoming[i]));
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                if (!retained.Contains(rowKeys[i]))
                {
                    rows.RemoveAt(i);
                    rowKeys.RemoveAt(i);
                }
            }
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            var next = incoming[i];
            var id = key(next);
            var match = i;
            while (match < rowKeys.Count && !comparer.Equals(rowKeys[match], id)) match++;
            if (match == rowKeys.Count)
            {
                rows.Insert(i, next);
                rowKeys.Insert(i, id);
                continue;
            }

            if (match != i)
            {
                rows.Move(match, i);
                var movedKey = rowKeys[match];
                rowKeys.RemoveAt(match);
                rowKeys.Insert(i, movedKey);
            }

            if (!unchanged(rows[i], next)) rows[i] = next;
        }

        while (rows.Count > incoming.Count)
        {
            var last = rows.Count - 1;
            rows.RemoveAt(last);
            rowKeys.RemoveAt(last);
        }
    }
}
