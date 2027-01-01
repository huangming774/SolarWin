using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// Listens for call-related WebSocket packets and shows a ringing incoming-call state.
/// Packet type matching is intentionally loose (server event names vary by version).
/// </summary>
public sealed class IncomingCallService : IIncomingCallService, IDisposable
{
    private static readonly TimeSpan CallSuppressionDuration = TimeSpan.FromHours(4);
    private static readonly TimeSpan RoomSuppressionDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DeclinedRoomSuppressionDuration = TimeSpan.FromMinutes(30);
    private const int RingSampleRate = 44100;
    private const int RingToneDurationMs = 400;
    private const int RingPauseDurationMs = 900;
    private static readonly byte[] ToneAPcm = CreateTonePcm16(480, RingToneDurationMs, 0.12);
    private static readonly byte[] ToneBPcm = CreateTonePcm16(620, RingToneDurationMs, 0.12);

    private readonly IChatWebSocketService _ws;
    private readonly IAuthService _auth;
    private readonly ISystemNotificationService _system;
    private readonly IToastService _toast;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _suppressedInvites = new(StringComparer.OrdinalIgnoreCase);
    private bool _hooked;
    private IncomingCallInfo? _current;
    private CancellationTokenSource? _ringCts;
    private WaveOutEvent? _ringOut;

    public IncomingCallService(
        IChatWebSocketService ws,
        IAuthService auth,
        ISystemNotificationService system,
        IToastService toast)
    {
        _ws = ws;
        _auth = auth;
        _system = system;
        _toast = toast;
    }

    public bool HasIncoming => Current is not null;

    public IncomingCallInfo? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler? Changed;

    public void Start()
    {
        if (!_auth.IsAuthenticated)
        {
            return;
        }

        lock (_gate)
        {
            if (_hooked)
            {
                return;
            }

            _hooked = true;
            _ws.PacketReceived += OnPacket;
            _auth.AuthenticationStateChanged += OnAuthChanged;
        }

        _ = EnsureConnectedAsync();
    }

    public void Stop()
    {
        var wasHooked = false;
        lock (_gate)
        {
            if (_hooked)
            {
                _hooked = false;
                wasHooked = true;
                _ws.PacketReceived -= OnPacket;
                _auth.AuthenticationStateChanged -= OnAuthChanged;
            }
        }

        Clear(raise: wasHooked);
        StopRing(force: true);
    }

    public void PresentInvite(IncomingCallInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.RoomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            PruneSuppressedInvites_NoLock();
            var inviteKey = GetInviteKey(info);
            if (IsSuppressed_NoLock(inviteKey)
                || IsSuppressed_NoLock(GetRoomKey(info.RoomId)))
            {
                return;
            }

            // Repeated state packets for one invite must not restart ringing/toasts.
            if (_current is { } current
                && string.Equals(GetInviteKey(current), inviteKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _current = info;
        }

        StartRing(info);
        try
        {
            _system.Show(
                "来电 · " + info.DisplayTitle,
                info.DisplaySubtitle,
                $"solian://chat/{info.RoomId:D}");
        }
        catch
        {
            // ignore
        }

        _toast.ShowInAppOnly($"来电：{info.DisplayTitle} — {info.DisplaySubtitle}");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MarkOutgoingCall(Guid roomId, Guid? callId = null)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        var clearedCurrent = false;
        lock (_gate)
        {
            PruneSuppressedInvites_NoLock();
            _suppressedInvites[GetRoomKey(roomId)] = DateTimeOffset.UtcNow + RoomSuppressionDuration;
            if (callId is { } id && id != Guid.Empty)
            {
                _suppressedInvites[$"call:{id:N}"] = DateTimeOffset.UtcNow + CallSuppressionDuration;
            }

            if (_current is { } current
                && (current.RoomId == roomId
                    || (callId is { } currentCallId && current.CallId == currentCallId)))
            {
                _current = null;
                clearedCurrent = true;
                StopRingCore();
            }
        }

        if (clearedCurrent)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void CancelOutgoingCall(Guid roomId)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _suppressedInvites.Remove(GetRoomKey(roomId));
        }
    }

    public void Decline()
    {
        lock (_gate)
        {
            SuppressCurrentInvite_NoLock();
            _current = null;
            StopRingCore();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IncomingCallInfo? Accept()
    {
        IncomingCallInfo? info;
        lock (_gate)
        {
            info = _current;
            SuppressCurrentInvite_NoLock();
            _current = null;
            StopRingCore();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return info;
    }

    private async Task EnsureConnectedAsync()
    {
        try { await _ws.ConnectAsync().ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[IncomingCall] connect: {ex.GetType().Name}"); }
    }

    private void OnAuthChanged(object? sender, EventArgs e)
    {
        if (!_auth.IsAuthenticated)
        {
            Clear(raise: true);
            StopRing(force: true);
            return;
        }

        _ = EnsureConnectedAsync();
    }

    private void OnPacket(object? sender, ChatWsPacket packet)
    {
        if (LooksLikeCallEnded(packet.Type))
        {
            HandleCallEnded(packet);
            return;
        }

        if (!LooksLikeCallInvite(packet.Type))
        {
            // Some deployments embed invite in notification / message meta
            if (!LooksLikeCallInvite(packet.RawJson))
            {
                return;
            }
        }

        if (!TryParseInvite(packet, out var info) || info is null)
        {
            return;
        }

        // Ignore own invites if caller id matches me
        var me = _auth.CurrentAccount?.Id;
        if (me is { } myId
            && Guid.TryParse(info.CallerId, out var caller)
            && caller == myId)
        {
            return;
        }

        PresentInvite(info);
    }

    private static bool LooksLikeCallInvite(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text;
        return t.Contains("call.invite", StringComparison.OrdinalIgnoreCase)
               || t.Contains("call_invite", StringComparison.OrdinalIgnoreCase)
               || t.Contains("realtime.invite", StringComparison.OrdinalIgnoreCase)
               || t.Contains("realtime_invite", StringComparison.OrdinalIgnoreCase)
               || string.Equals(t.Trim(), "chat.realtime", StringComparison.OrdinalIgnoreCase)
               || (t.Contains("invite", StringComparison.OrdinalIgnoreCase) && t.Contains("call", StringComparison.OrdinalIgnoreCase))
               || (t.Contains("invite", StringComparison.OrdinalIgnoreCase) && t.Contains("realtime", StringComparison.OrdinalIgnoreCase))
               || (t.Contains("ring", StringComparison.OrdinalIgnoreCase) && t.Contains("call", StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeCallEnded(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text;
        var isCall = t.Contains("call", StringComparison.OrdinalIgnoreCase)
                     || t.Contains("realtime", StringComparison.OrdinalIgnoreCase);
        return isCall
               && (t.Contains("ended", StringComparison.OrdinalIgnoreCase)
                   || t.Contains("terminated", StringComparison.OrdinalIgnoreCase)
                   || t.Contains("hangup", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseInvite(ChatWsPacket packet, out IncomingCallInfo? info)
    {
        info = null;
        try
        {
            JsonElement root;
            if (packet.Data is { ValueKind: JsonValueKind.Object } data)
            {
                root = data;
            }
            else if (!string.IsNullOrWhiteSpace(packet.RawJson))
            {
                using var doc = JsonDocument.Parse(packet.RawJson);
                root = doc.RootElement;
                if (root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object)
                {
                    root = nested;
                }
            }
            else
            {
                return false;
            }

            var roomId = TryGetGuid(root, "room_id", "chat_room_id", "roomId", "chatRoomId");
            if (roomId is null || roomId == Guid.Empty)
            {
                // nested room object
                if (root.TryGetProperty("room", out var room) && room.ValueKind == JsonValueKind.Object)
                {
                    roomId = TryGetGuid(room, "id", "room_id");
                }
            }

            if (roomId is null || roomId == Guid.Empty)
            {
                return false;
            }

            var caller = TryGetString(root, "caller_name", "from_name", "sender_name", "inviter_name", "name")
                         ?? TryNestedName(root, "caller", "from", "sender", "inviter", "account");
            var callerId = TryGetString(root, "caller_id", "from_id", "sender_id", "inviter_id", "account_id")
                           ?? TryNestedId(root, "caller", "from", "sender", "inviter", "account");
            var title = TryGetString(root, "room_title", "room_name", "title")
                        ?? TryNestedName(root, "room", "chat_room");
            var callId = TryGetGuid(root, "call_id", "callId", "session_id", "sessionId");

            info = new IncomingCallInfo
            {
                RoomId = roomId.Value,
                CallId = callId,
                RoomTitle = title,
                CallerName = caller,
                CallerId = callerId,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Guid? TryGetGuid(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var p))
            {
                continue;
            }

            if (p.ValueKind == JsonValueKind.String && Guid.TryParse(p.GetString(), out var g))
            {
                return g;
            }

            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out g))
            {
                return g;
            }
        }

        return null;
    }

    private static string? TryGetString(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String)
            {
                var s = p.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
        }

        return null;
    }

    private static string? TryNestedName(JsonElement el, params string[] objects)
    {
        foreach (var o in objects)
        {
            if (!el.TryGetProperty(o, out var obj) || obj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var s = TryGetString(obj, "nick", "name", "username", "display_name");
            if (!string.IsNullOrWhiteSpace(s))
            {
                return s;
            }
        }

        return null;
    }

    private static string? TryNestedId(JsonElement el, params string[] objects)
    {
        foreach (var o in objects)
        {
            if (!el.TryGetProperty(o, out var obj) || obj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var s = TryGetString(obj, "id", "account_id");
            if (!string.IsNullOrWhiteSpace(s))
            {
                return s;
            }
        }

        return null;
    }

    private void Clear(bool raise)
    {
        var hadCurrent = false;
        lock (_gate)
        {
            hadCurrent = _current is not null;
            _current = null;
            _suppressedInvites.Clear();
            StopRingCore();
        }

        if (raise || hadCurrent)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void HandleCallEnded(ChatWsPacket packet)
    {
        if (!TryParseInvite(packet, out var ended) || ended is null)
        {
            return;
        }

        var changed = false;
        lock (_gate)
        {
            var callKey = ended.CallId is { } callId && callId != Guid.Empty
                ? $"call:{callId:N}"
                : null;
            if (callKey is not null)
            {
                _suppressedInvites.Remove(callKey);
            }

            _suppressedInvites.Remove($"room:{ended.RoomId:N}");
            if (_current is { } current
                && (current.RoomId == ended.RoomId
                    || (ended.CallId is { } endedCallId && current.CallId == endedCallId)))
            {
                _current = null;
                changed = true;
                StopRingCore();
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SuppressCurrentInvite_NoLock()
    {
        if (_current is not { } current)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _suppressedInvites[GetRoomKey(current.RoomId)] = now + DeclinedRoomSuppressionDuration;
        if (current.CallId is { } callId && callId != Guid.Empty)
        {
            _suppressedInvites[GetInviteKey(current)] = now + CallSuppressionDuration;
        }
        PruneSuppressedInvites_NoLock();
    }

    private bool IsSuppressed_NoLock(string key)
        => _suppressedInvites.TryGetValue(key, out var until)
           && until > DateTimeOffset.UtcNow;

    private void PruneSuppressedInvites_NoLock()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _suppressedInvites
                     .Where(pair => pair.Value <= now)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _suppressedInvites.Remove(key);
        }
    }

    private static string GetInviteKey(IncomingCallInfo info)
        => info.CallId is { } callId && callId != Guid.Empty
            ? $"call:{callId:N}"
            : GetRoomKey(info.RoomId);

    private static string GetRoomKey(Guid roomId) => $"room:{roomId:N}";

    private void StartRing(IncomingCallInfo expected)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected)) return;
            StopRing(force: true);
            _ringCts = new CancellationTokenSource();
            var ct = _ringCts.Token;
            _ = RingLoopAsync(ct);
        }
    }

    private async Task RingLoopAsync(CancellationToken ct)
    {
        WaveOutEvent? wo = null;
        try
        {
            var format = new WaveFormat(RingSampleRate, 16, 1);
            var buffer = new BufferedWaveProvider(format)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(2),
            };
            wo = new WaveOutEvent { DesiredLatency = 80 };
            wo.Init(buffer);

            lock (_gate)
            {
                if (ct.IsCancellationRequested)
                {
                    wo.Dispose();
                    wo = null;
                    return;
                }

                _ringOut = wo;
            }

            wo.Play();
            while (!ct.IsCancellationRequested)
            {
                buffer.AddSamples(ToneAPcm, 0, ToneAPcm.Length);
                await Task.Delay(RingToneDurationMs, ct).ConfigureAwait(false);
                buffer.AddSamples(ToneBPcm, 0, ToneBPcm.Length);
                await Task.Delay(RingToneDurationMs + RingPauseDurationMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // expected
        }
        catch
        {
            // ignore audio device errors
        }
        finally
        {
            if (wo is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_ringOut, wo))
                    {
                        _ringOut = null;
                    }
                }

                try { wo.Stop(); } catch { }
                try { wo.Dispose(); } catch { }
            }
        }
    }

    private static byte[] CreateTonePcm16(double frequencyHz, int durationMs, double gain)
    {
        var generator = new SignalGenerator(RingSampleRate, 1)
        {
            Gain = gain,
            Frequency = frequencyHz,
            Type = SignalGeneratorType.Sin,
        };
        var provider = generator.Take(TimeSpan.FromMilliseconds(durationMs)).ToWaveProvider16();
        var byteCount = (RingSampleRate * durationMs / 1000) * 2;
        var pcm = new byte[byteCount];
        var offset = 0;
        while (offset < pcm.Length)
        {
            var read = provider.Read(pcm, offset, pcm.Length - offset);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        // Apply a 5 ms linear fade-in/fade-out ramp so repeated buffered pulses never click.
        var rampSamples = Math.Min(offset / 4, RingSampleRate * 5 / 1000);
        for (var i = 0; i < rampSamples; i++)
        {
            var factor = (double)i / rampSamples;
            var headIdx = i * 2;
            var headSample = (short)(BitConverter.ToInt16(pcm, headIdx) * factor);
            pcm[headIdx] = (byte)(headSample & 0xFF);
            pcm[headIdx + 1] = (byte)((headSample >> 8) & 0xFF);

            var tailIdx = offset - 2 - (i * 2);
            if (tailIdx >= 0)
            {
                var tailSample = (short)(BitConverter.ToInt16(pcm, tailIdx) * factor);
                pcm[tailIdx] = (byte)(tailSample & 0xFF);
                pcm[tailIdx + 1] = (byte)((tailSample >> 8) & 0xFF);
            }
        }

        return pcm;
    }

    private void StopRing(bool force = false)
    {
        lock (_gate)
        {
            if (!force && _current is not null) return;
            StopRingCore();
        }
    }

    private void StopRingCore()
    {
        try
        {
            _ringCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            _ringCts?.Dispose();
        }
        catch
        {
            // ignore
        }

        _ringCts = null;
        try
        {
            _ringOut?.Stop();
            _ringOut?.Dispose();
        }
        catch
        {
            // ignore
        }

        _ringOut = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
