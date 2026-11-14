using System.Text.Json;

namespace SolarWin.Services;

/// <summary>Per-account non-secret receipt journal. An interrupted native mutation is
/// deliberately ambiguous and must fail closed, never be silently replayed or acked.</summary>
internal sealed class MlsEnvelopeJournal
{
    private readonly string _path;
    private readonly Dictionary<Guid, bool> _entries;
    public MlsEnvelopeJournal(string path)
    {
        _path = path;
        _entries = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<Guid, bool>>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException("Invalid MLS envelope receipt journal.")
            : new();
    }
    public bool IsApplied(Guid id) => _entries.TryGetValue(id, out var applied) && applied;
    public bool IsUncertain(Guid id) => _entries.TryGetValue(id, out var applied) && !applied;
    public void Mark(Guid id, bool applied)
    {
        _entries[id] = applied;
        Save();
    }
    public void Remove(Guid id)
    {
        _entries.Remove(id);
        Save();
    }
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _entries);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
