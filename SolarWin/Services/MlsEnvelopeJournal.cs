using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWin.Services;

/// <summary>Per-account non-secret receipt journal. An interrupted native mutation is
/// deliberately ambiguous and must fail closed, never be silently replayed or acked.</summary>
internal sealed class MlsEnvelopeJournal
{
    private readonly string _path;
    private readonly string _directory;
    private readonly Dictionary<Guid, Entry> _entries;
    private bool _directoryEnsured;

    private readonly record struct Entry(
        [property: JsonPropertyName("applied")] bool Applied,
        [property: JsonPropertyName("group")] string? GroupId);

    public MlsEnvelopeJournal(string path)
    {
        _path = path;
        _directory = Path.GetDirectoryName(path) ?? string.Empty;
        _entries = new Dictionary<Guid, Entry>();

        if (!File.Exists(path))
        {
            return;
        }

        var raw = JsonSerializer.Deserialize<Dictionary<Guid, JsonElement>>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Invalid MLS envelope receipt journal.");

        foreach (var (id, element) in raw)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.True:
                    _entries[id] = new Entry(Applied: true, GroupId: null);
                    break;
                case JsonValueKind.False:
                    _entries[id] = new Entry(Applied: false, GroupId: null);
                    break;
                case JsonValueKind.Object:
                    if (!element.TryGetProperty("applied", out var appliedProp)
                        || appliedProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new InvalidDataException("Invalid MLS envelope receipt journal entry.");
                    }

                    string? groupId = null;
                    if (element.TryGetProperty("group", out var groupProp)
                        && groupProp.ValueKind == JsonValueKind.String)
                    {
                        groupId = groupProp.GetString();
                    }

                    _entries[id] = new Entry(appliedProp.GetBoolean(), groupId);
                    break;
                default:
                    throw new InvalidDataException("Invalid MLS envelope receipt journal value.");
            }
        }
    }

    public bool IsApplied(Guid id) => _entries.TryGetValue(id, out var entry) && entry.Applied;

    public bool IsUncertain(Guid id) => _entries.TryGetValue(id, out var entry) && !entry.Applied;

    public void Mark(Guid id, bool applied, string? groupId = null)
    {
        if (groupId is null && _entries.TryGetValue(id, out var existing))
        {
            groupId = existing.GroupId;
        }

        var next = new Entry(applied, groupId);
        if (_entries.TryGetValue(id, out var current) && current == next)
        {
            return;
        }

        _entries[id] = next;
        Save(flushToDisk: true);
    }

    public void Remove(Guid id)
    {
        if (_entries.Remove(id))
        {
            // Post-ack cleanup does not require a physical disk barrier: even if power is lost
            // before the OS flushes the page cache, an "applied: true" record is idempotent.
            Save(flushToDisk: false);
        }
    }

    /// <summary>
    /// Clears all receipt/uncertain entries belonging to <paramref name="groupId"/> (plus any legacy
    /// untagged uncertain entries) during explicit manual group reset &amp; re-bootstrap.
    /// </summary>
    public void ClearGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId) || _entries.Count == 0)
        {
            return;
        }

        List<Guid>? toRemove = null;
        foreach (var (id, entry) in _entries)
        {
            if (string.Equals(entry.GroupId, groupId, StringComparison.Ordinal)
                || (entry.GroupId is null && !entry.Applied))
            {
                toRemove ??= [];
                toRemove.Add(id);
            }
        }

        if (toRemove is null)
        {
            return;
        }

        foreach (var id in toRemove)
        {
            _entries.Remove(id);
        }

        Save(flushToDisk: true);
    }

    private void Save(bool flushToDisk)
    {
        if (!_directoryEnsured && !string.IsNullOrEmpty(_directory))
        {
            Directory.CreateDirectory(_directory);
            _directoryEnsured = true;
        }

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _entries);
                if (flushToDisk)
                {
                    stream.Flush(flushToDisk: true);
                }
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
