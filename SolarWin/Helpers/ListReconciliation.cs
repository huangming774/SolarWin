using System.Collections.ObjectModel;

namespace SolarWin.Helpers;

/// <summary>Update a bounded, ordered list while keeping unchanged rows and their containers.</summary>
internal static class ListReconciliation
{
    public static void Apply<T, TKey>(ObservableCollection<T> rows, IReadOnlyList<T> incoming,
        Func<T, TKey> key, Func<T, T, bool> unchanged)
    {
        var comparer = EqualityComparer<TKey>.Default;
        // Removing a leading item must not move every remaining list container.
        if (rows.Count > 0)
        {
            var retained = incoming.Select(key).ToHashSet(comparer);
            for (var i = rows.Count - 1; i >= 0; i--)
                if (!retained.Contains(key(rows[i]))) rows.RemoveAt(i);
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            var next = incoming[i];
            var id = key(next);
            var match = i;
            while (match < rows.Count && !comparer.Equals(key(rows[match]), id)) match++;
            if (match == rows.Count)
            {
                rows.Insert(i, next);
                continue;
            }

            if (match != i) rows.Move(match, i);
            if (!unchanged(rows[i], next)) rows[i] = next;
        }

        while (rows.Count > incoming.Count) rows.RemoveAt(rows.Count - 1);
    }
}
