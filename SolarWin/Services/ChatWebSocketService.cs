using System.Net.WebSockets;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// ClientWebSocket to Solian gateway <c>/ws</c> with Bearer auth + ping heartbeat.
/// </summary>
public sealed class ChatWebSocketService : IChatWebSocketService
{
    public const string WsUrl = "wss://api.solian.app/ws";
    private const int PacketQueueCapacity = 256;

    private readonly ITokenStorage _tokenStorage;
    private readonly Func<ClientWebSocket, Uri, CancellationToken, Task> _connect;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _loopCts;
    private Task? _receiveTask;
    private Task? _packetTask;
    private Task? _heartbeatTask;
    private Channel<string>? _packetChannel;
    private int _generation;
    private readonly object _reconnectSync = new();
    private CancellationTokenSource _reconnectCts = new();
    private Task? _reconnectTask;
    private long _reconnectRunId;
    private bool _reconnectRequested;
    private bool _disposed;
    private bool _reconnectEnabled;

    public ChatWebSocketService(ITokenStorage tokenStorage)
        : this(tokenStorage, (socket, uri, token) => socket.ConnectAsync(uri, token), Task.Delay) { }

    internal ChatWebSocketService(ITokenStorage tokenStorage,
        Func<ClientWebSocket, Uri, CancellationToken, Task> connect,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _tokenStorage = tokenStorage;
        _connect = connect;
        _delay = delay;
    }

    public ChatWsConnectionState State { get; private set; } = ChatWsConnectionState.Disconnected;

    public event EventHandler<ChatWsConnectionState>? StateChanged;

    public event EventHandler<ChatWsPacket>? PacketReceived;

    public event Func<ChatWsPacket, CancellationToken, Task>? OrderedPacketReceived;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            CancellationToken reconnectToken;
            lock (_reconnectSync)
            {
                _reconnectEnabled = true;
                reconnectToken = _reconnectCts.Token;
            }
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, reconnectToken);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            if (State is ChatWsConnectionState.Connected or ChatWsConnectionState.Connecting)
            {
                return;
            }

            await DisconnectCoreAsync().ConfigureAwait(false);

            var token = await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                SetState(ChatWsConnectionState.Error);
                return;
            }

            SetState(ChatWsConnectionState.Connecting);
            var gen = Interlocked.Increment(ref _generation);

            _socket = new ClientWebSocket();
            _socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

            try
            {
                await _connect(_socket, new Uri(WsUrl), connectTimeout.Token).ConfigureAwait(false);
            }
            catch
            {
                _socket.Dispose();
                _socket = null;
                SetState(ChatWsConnectionState.Error);
                ScheduleReconnect();
                throw;
            }

            if (gen != _generation)
            {
                return;
            }

            SetState(ChatWsConnectionState.Connected);
            _loopCts = new CancellationTokenSource();
            var loopToken = _loopCts.Token;
            _packetChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(PacketQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
                // Never lose ordered chat events: apply backpressure to the receive loop.
                FullMode = BoundedChannelFullMode.Wait,
            });
            _packetTask = ProcessPacketsAsync(gen, _packetChannel.Reader, loopToken);
            _receiveTask = ReceiveLoopAsync(gen, _packetChannel.Writer, loopToken);
            _heartbeatTask = HeartbeatLoopAsync(gen, loopToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        lock (_reconnectSync)
        {
            _reconnectEnabled = false;
            _reconnectCts.Cancel();
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
            SetState(ChatWsConnectionState.Disconnected);
            lock (_reconnectSync)
            {
                _reconnectCts.Dispose();
                _reconnectCts = new CancellationTokenSource();
                _reconnectTask = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TrySendPingAsync(CancellationToken cancellationToken = default)
    {
        return await TrySendPacketAsync("ping", null, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> TrySendReadReceiptAsync(Guid roomId, CancellationToken cancellationToken = default)
        => roomId == Guid.Empty
            ? Task.FromResult(false)
            : TrySendPacketAsync("messages.read", new { chat_room_id = roomId }, cancellationToken: cancellationToken);

    public async Task<bool> TrySendPacketAsync(
        string type,
        object? data,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open } || string.IsNullOrWhiteSpace(type))
        {
            return false;
        }

        var entered = false;
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (!ReferenceEquals(socket, _socket) || socket.State != WebSocketState.Open) return false;
            var json = JsonSerializer.Serialize(new { type, endpoint, data }, JsonDefaults.Options);
            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatWebSocket] Send failed: {ex.GetType().Name}");
            return false;
        }
        finally { if (entered) _sendGate.Release(); }
    }

    private async Task ReceiveLoopAsync(
        int generation,
        ChannelWriter<string> packetWriter,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var sb = new StringBuilder();
        var decoder = new UTF8Encoding(false, true).GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];

        while (!cancellationToken.IsCancellationRequested && generation == _generation)
        {
            var socket = _socket;
            if (socket is not { State: WebSocketState.Open })
            {
                break;
            }

            try
            {
                sb.Clear();
                decoder.Reset();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        packetWriter.TryComplete();
                        if (generation == _generation)
                        {
                            SetState(ChatWsConnectionState.Disconnected);
                            ScheduleReconnect();
                        }
                        return;
                    }

                    var count = decoder.GetChars(buffer, 0, result.Count, chars, 0, result.EndOfMessage);
                    sb.Append(chars, 0, count);
                    if (sb.Length > 4 * 1024 * 1024) throw new InvalidDataException("WebSocket message exceeds size limit.");
                }
                while (!result.EndOfMessage);

                await packetWriter.WriteAsync(sb.ToString(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (generation == _generation)
                {
                    SetState(ChatWsConnectionState.Error);
                    ScheduleReconnect();
                }

                break;
            }
        }

        packetWriter.TryComplete();
    }

    private async Task ProcessPacketsAsync(
        int generation,
        ChannelReader<string> packetReader,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var raw in packetReader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (generation != _generation)
                {
                    break;
                }

                try
                {
                    await HandleRawPacketAsync(raw, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A subscriber must not kill the sole packet consumer and stall receive.
                    Debug.WriteLine($"[ChatWebSocket] Packet dispatch failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // normal shutdown
        }
    }

    private async Task HeartbeatLoopAsync(int generation, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && generation == _generation)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(45), cancellationToken).ConfigureAwait(false);
                if (generation != _generation)
                {
                    break;
                }

                if (!await TrySendPingAsync(cancellationToken).ConfigureAwait(false)
                    && !cancellationToken.IsCancellationRequested && generation == _generation)
                {
                    SetState(ChatWsConnectionState.Error);
                    ScheduleReconnect();
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleRawPacketAsync(string raw, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            if (string.Equals(type, "pong", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(type, "error.dupe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "error", StringComparison.OrdinalIgnoreCase))
            {
                var err = root.TryGetProperty("error_message", out var em) ? em.GetString()
                    : root.TryGetProperty("errorMessage", out var em2) ? em2.GetString() : null;
                PacketReceived?.Invoke(this, new ChatWsPacket
                {
                    Type = type,
                    ErrorMessage = err,
                    RawJson = raw,
                });
                return;
            }

            JsonElement? data = null;
            if (root.TryGetProperty("data", out var d) && d.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                data = d.Clone();
            }

            var endpoint = root.TryGetProperty("endpoint", out var ep) ? ep.GetString() : null;
            var packet = new ChatWsPacket
            {
                Type = type,
                Data = data,
                Endpoint = endpoint,
                RawJson = raw,
            };
            PacketReceived?.Invoke(this, packet);
            var orderedHandlers = OrderedPacketReceived;
            if (orderedHandlers is not null)
            {
                foreach (Func<ChatWsPacket, CancellationToken, Task> handler in orderedHandlers.GetInvocationList())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await handler(packet, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (JsonException)
        {
            // ignore malformed
        }
    }

    private void ScheduleReconnect()
    {
        lock (_reconnectSync)
        {
            if (_disposed || !_reconnectEnabled || _reconnectCts.IsCancellationRequested) return;
            if (_reconnectTask is { IsCompleted: false })
            {
                _reconnectRequested = true;
                return;
            }

            _reconnectRequested = false;
            var runId = ++_reconnectRunId;
            var token = _reconnectCts.Token;
            _reconnectTask = Task.Run(() => ReconnectLoopAsync(runId, token));
        }
    }

    private async Task ReconnectLoopAsync(long runId, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; !cancellationToken.IsCancellationRequested; attempt++)
            {
                await _delay(TimeSpan.FromSeconds(Math.Min(30, 1.5 * Math.Pow(2, Math.Min(attempt, 5)))), cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false))) return;
                lock (_reconnectSync) _reconnectRequested = false;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await ConnectAsync(timeout.Token).ConfigureAwait(false);
                    lock (_reconnectSync)
                    {
                        if (!_reconnectRequested && State == ChatWsConnectionState.Connected)
                        {
                            if (_reconnectRunId == runId) _reconnectTask = null;
                            return;
                        }

                        _reconnectRequested = false;
                    }

                    // An immediate disconnect raced with ConnectAsync completing; reset backoff and retry.
                    attempt = -1;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception ex) { Debug.WriteLine($"[WS] reconnect failed: {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            lock (_reconnectSync)
            {
                if (_reconnectRunId == runId)
                {
                    _reconnectTask = null;
                    _reconnectRequested = false;
                }
            }
        }
    }

    private async Task DisconnectCoreAsync()
    {
        Interlocked.Increment(ref _generation);
        try
        {
            _loopCts?.Cancel();
            _packetChannel?.Writer.TryComplete();
        }
        catch
        {
            // ignore
        }

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (_heartbeatTask is not null)
        {
            try
            {
                await _heartbeatTask.ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (_packetTask is not null)
        {
            try
            {
                await _packetTask.ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        _loopCts?.Dispose();
        _loopCts = null;
        _receiveTask = null;
        _packetTask = null;
        _heartbeatTask = null;
        _packetChannel = null;

        if (_socket is not null)
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeTimeout.Token)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                // ignore
            }

            _socket.Dispose();
            _socket = null;
        }
    }

    private void SetState(ChatWsConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(this, state);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
    }
}
