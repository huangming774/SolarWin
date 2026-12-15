using System.Buffers;

namespace SolarWin.Helpers;

/// <summary>
/// Bounds encoded payloads from the first read through decoding and optional disk write.
/// Only active disk/download workers can wait here. Speculative work leaves space for a visible file.
/// </summary>
internal sealed class EncodedImageBudget
{
    private readonly int _capacity;
    private readonly int _fileLimit;
    private readonly object _gate = new();
    private int _used;
    private TaskCompletionSource? _space;

    internal EncodedImageBudget(int capacity, int fileLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2 * fileLimit);
        _capacity = capacity;
        _fileLimit = fileLimit;
    }

    internal async Task<Payload?> ReadAsync(Stream source, long? length,
        ImageLoadRegistry.Operation operation, CancellationToken cancellationToken)
    {
        if (length is <= 0 || length > _fileLimit) return null;
        var reserved = (int)(length ?? _fileLimit);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task available;
            lock (_gate)
            {
                var limit = operation.Priority == WorkPriority.Low ? _capacity - _fileLimit : _capacity;
                if (reserved <= limit - _used)
                {
                    _used += reserved;
                    break;
                }
                available = (_space ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await available.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        byte[]? rented = null;
        var ownedByPayload = false;
        try
        {
            int count;
            if (length.HasValue)
            {
                rented = ArrayPool<byte>.Shared.Rent(reserved);
                await source.ReadExactlyAsync(rented.AsMemory(0, reserved), cancellationToken).ConfigureAwait(false);
                count = reserved;
            }
            else
            {
                // Chunked or decompressed stream. Reserve the maximum up front to avoid
                // deadlocks between partially-filled buffers, grow via ArrayPool to avoid LOH churn,
                // then return unused budget capacity once the true length is known.
                const int initialChunk = 65536;
                rented = ArrayPool<byte>.Shared.Rent(Math.Min(initialChunk, reserved));
                count = 0;
                while (true)
                {
                    if (count == reserved)
                    {
                        var probe = ArrayPool<byte>.Shared.Rent(1);
                        int extra;
                        try
                        {
                            extra = await source.ReadAsync(probe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                        }
                        finally { ArrayPool<byte>.Shared.Return(probe); }

                        if (extra > 0) return null;
                        break;
                    }

                    if (count == rented.Length)
                    {
                        var nextSize = Math.Min(reserved, rented.Length * 2);
                        var grown = ArrayPool<byte>.Shared.Rent(nextSize);
                        Buffer.BlockCopy(rented, 0, grown, 0, count);
                        ArrayPool<byte>.Shared.Return(rented);
                        rented = grown;
                    }

                    var step = Math.Min(rented.Length - count, reserved - count);
                    var n = await source.ReadAsync(rented.AsMemory(count, step), cancellationToken)
                        .ConfigureAwait(false);
                    if (n == 0) break;
                    count += n;
                }

                if (count == 0) return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var payload = new Payload(this, rented, count, charged: count);
            ownedByPayload = true;
            reserved -= count;
            return payload;
        }
        finally
        {
            if (!ownedByPayload && rented is not null) ArrayPool<byte>.Shared.Return(rented);
            if (reserved > 0) Release(reserved);
        }
    }

    private void Release(int size)
    {
        TaskCompletionSource? notify;
        lock (_gate)
        {
            _used -= size;
            notify = _space;
            _space = null;
        }
        notify?.TrySetResult();
    }

    internal sealed class Payload(EncodedImageBudget owner, byte[] bytes, int count, int charged) : IDisposable
    {
        private byte[]? _data = bytes;
        internal int Length => count;
        internal ReadOnlyMemory<byte> Memory => (_data ?? Array.Empty<byte>()).AsMemory(0, count);
        internal MemoryStream OpenStream() => new(_data ?? throw new ObjectDisposedException(nameof(Payload)), 0, count, writable: false, publiclyVisible: true);

        public void Dispose()
        {
            var data = Interlocked.Exchange(ref _data, null);
            if (data is not null)
            {
                ArrayPool<byte>.Shared.Return(data);
                owner.Release(charged);
            }
        }
    }
}
