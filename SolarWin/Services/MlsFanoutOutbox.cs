using System.Text.Json;

namespace SolarWin.Services;

/// <summary>
/// Persists a member-add Commit and Welcome after the local group has merged them
/// and before the network fanout finishes. A restarted client sends the same bytes.
/// </summary>
internal sealed class MlsFanoutOutbox
{
    private readonly string _path;
    private readonly List<Pending> _items;

    public MlsFanoutOutbox(string path)
    {
        _path = path;
        _items = File.Exists(path)
            ? JsonSerializer.Deserialize<List<Pending>>(File.ReadAllBytes(path)) ?? []
            : [];
    }

    public IReadOnlyList<Pending> Snapshot() => _items.ToArray();

    public Pending? FindByGroup(string groupId)
        => _items.FirstOrDefault(item => string.Equals(item.GroupId, groupId, StringComparison.Ordinal));

    public void Save(Pending pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        _items.RemoveAll(item => item.OperationId == pending.OperationId);
        _items.Add(pending);
        Persist();
    }

    public void Remove(string operationId)
    {
        if (_items.RemoveAll(item => item.OperationId == operationId) > 0)
        {
            Persist();
        }
    }

    public async Task<bool> SendOrKeepAsync(
        Pending pending,
        Func<Pending, CancellationToken, Task> send,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(send);
        Save(pending);
        try
        {
            await send(pending, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        Remove(pending.OperationId);
        return true;
    }

    private void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _items);
                stream.Flush(flushToDisk: true);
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

    public sealed class Pending
    {
        public string OperationId { get; set; } = string.Empty;
        public string GroupId { get; set; } = string.Empty;
        public long Epoch { get; set; }
        public byte[] Commit { get; set; } = [];
        public byte[] Welcome { get; set; } = [];
        public Dictionary<string, List<string>> Targets { get; set; } = new(StringComparer.Ordinal);
    }
}
