using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LiveKit.Proto;
using LiveKit.Rtc;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using NAudio.Wave;
using SolarWin.Helpers;
using SolarWin.Models;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Graphics.DirectX;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using RoomOptions = LiveKit.Rtc.RoomOptions;
using TrackPublishOptions = LiveKit.Rtc.TrackPublishOptions;

namespace SolarWin.Services;

/// <summary>
/// LiveKit RTC: mic/speaker/camera device selection, multi-remote video tiles,
/// screen share, sidetone, connection quality + reconnect status.
/// </summary>
public sealed class LiveKitRealtimeCallService : IRealtimeCallService
{
    private const int SampleRate = 48000;
    private const int Channels = 1;
    private const int SurfaceShrinkAfterFrames = 120;

    private readonly object _gate = new();
    private readonly object _canvasDeviceGate = new();
    private readonly IToastService? _toast;
    private readonly ConcurrentDictionary<string, RemoteAudioSink> _audioSinks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteVideoSubscription> _videoLoops = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _qualityByIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CallVideoTile> _tilesByKey = new(StringComparer.Ordinal);
    // Per-tile frame handoff: latest-wins gate + double buffer so a slow UI thread
    // drops frames instead of piling multi-MB closures onto the DispatcherQueue.
    private readonly ConcurrentDictionary<string, TileFrameState> _frameStates = new(StringComparer.Ordinal);
    private CanvasDevice? _videoCanvasDevice;
    private volatile bool _videoPreviewVisible = true;
    private const int MaxPreviewSurfaceWidth = 640;
    private const int MaxPreviewSurfaceHeight = 360;

    private Room? _room;
    private AudioSource? _audioSource;
    private LocalAudioTrack? _localAudioTrack;
    private VideoSource? _videoSource;
    private LocalVideoTrack? _localVideoTrack;
    private VideoSource? _screenSource;
    private LocalVideoTrack? _screenTrack;
    private ScreenCapturePublisher? _screenPublisher;
    private WaveInEvent? _mic;
    private WaveOutEvent? _sidetoneOut;
    private BufferedWaveProvider? _sidetoneBuffer;
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private CancellationTokenSource? _sessionCts;
    private DispatcherQueue? _uiQueue;
    private bool _micEnabled = true;
    private bool _cameraEnabled;
    private bool _screenEnabled;
    private bool _sidetoneEnabled;
    private byte[] _sidetoneScratch = [];
    private AudioFrame? _micFrameA;
    private AudioFrame? _micFrameB;
    private bool _useMicFrameA = true;
    private int _micCaptureInFlight;
    private bool _disposed;

    public LiveKitRealtimeCallService(IToastService? toast = null)
    {
        _toast = toast;
    }

    private sealed record RemoteVideoSubscription(
        CancellationTokenSource Cts,
        string TileKey,
        RemoteVideoTrack Track,
        string Identity);
    private int _micDeviceIndex = -1; // default device
    private int _speakerDeviceIndex = -1;
    private string? _cameraDeviceId;
    private string? _focusedIdentity;
    private List<MediaDeviceInfo> _mics = [];
    private List<MediaDeviceInfo> _speakers = [];
    private List<MediaDeviceInfo> _cameras = [];
    private List<string> _cameraIds = [];

    private Task? _deviceRefresh;

    public bool IsConnected { get; private set; }

    public bool IsConnecting { get; private set; }

    public bool IsMicEnabled => _micEnabled;

    public bool IsCameraEnabled => _cameraEnabled;

    public bool IsScreenShareEnabled => _screenEnabled;

    public bool IsSidetoneEnabled => _sidetoneEnabled;

    /// <summary>Latest normalized microphone RMS level in [0, 1], computed via SIMD.</summary>
    public float LocalMicRmsLevel { get; private set; }

    public bool IsReconnecting { get; private set; }

    public string? StatusText { get; private set; }

    public string? RoomName { get; private set; }

    public string ConnectionQualityText { get; private set; } = "未知";

    public ImageSource? LocalVideo { get; private set; }

    public ImageSource? FocusedRemoteVideo { get; private set; }

    public string? FocusedIdentity => _focusedIdentity;

    public ObservableCollection<CallVideoTile> VideoTiles { get; } = [];

    public IReadOnlyList<MediaDeviceInfo> Microphones => _mics;

    public IReadOnlyList<MediaDeviceInfo> Speakers => _speakers;

    public IReadOnlyList<MediaDeviceInfo> Cameras => _cameras;

    public int SelectedMicIndex =>
        _mics.FindIndex(m => m.Index == _micDeviceIndex);

    public int SelectedSpeakerIndex =>
        _speakers.FindIndex(m => m.Index == _speakerDeviceIndex);

    public int SelectedCameraIndex
    {
        get
        {
            if (string.IsNullOrEmpty(_cameraDeviceId))
            {
                return _cameras.Count > 0 ? 0 : -1;
            }

            var i = _cameraIds.IndexOf(_cameraDeviceId);
            return i >= 0 ? i : 0;
        }
    }

    private readonly List<RealtimeMediaParticipant> _participants = [];

    public IReadOnlyList<RealtimeMediaParticipant> Participants
    {
        get
        {
            lock (_gate)
            {
                return _participants.ToList();
            }
        }
    }

    public event EventHandler? StateChanged;

    public event EventHandler? ParticipantsChanged;

    public event EventHandler? VideoFrameUpdated;

    public event EventHandler? DevicesChanged;

    // Called on the UI dispatcher. Share an in-flight scan across panel toggles.
    public Task RefreshDeviceListsAsync() =>
        _deviceRefresh is { IsCompleted: false } pending ? pending : _deviceRefresh = ScanDevicesAsync();

    private async Task ScanDevicesAsync()
    {
        var audio = await Task.Run(EnumerateAudioDevices).ConfigureAwait(true);
        if (_disposed) return;
        _mics = audio.Mics;
        _speakers = audio.Speakers;
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        await LoadCamerasAsync().ConfigureAwait(true);
    }

    private static (List<MediaDeviceInfo> Mics, List<MediaDeviceInfo> Speakers) EnumerateAudioDevices()
    {
        var mics = new List<MediaDeviceInfo>();
        var micCount = WaveIn.DeviceCount;
        for (var i = 0; i < micCount; i++)
        {
            try
            {
                var caps = WaveIn.GetCapabilities(i);
                mics.Add(new MediaDeviceInfo { Index = i, Name = caps.ProductName });
            }
            catch
            {
                // skip
            }
        }

        var speakers = new List<MediaDeviceInfo>();
        var speakerCount = WaveOut.DeviceCount;
        for (var i = 0; i < speakerCount; i++)
        {
            try
            {
                var caps = WaveOut.GetCapabilities(i);
                speakers.Add(new MediaDeviceInfo { Index = i, Name = caps.ProductName });
            }
            catch
            {
                // skip
            }
        }

        return (mics, speakers);
    }

    private async Task LoadCamerasAsync()
    {
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (_disposed) return;
            var list = new List<MediaDeviceInfo>();
            var ids = new List<string>();
            var idx = 0;
            foreach (var d in devices)
            {
                list.Add(new MediaDeviceInfo { Index = idx, Name = d.Name });
                ids.Add(d.Id);
                idx++;
            }

            _cameras = list;
            _cameraIds = ids;
            if (_cameraDeviceId is null && ids.Count > 0)
            {
                _cameraDeviceId = ids[0];
            }

            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // ignore
        }
    }

    public async Task ConnectAsync(JoinCallResponse join, CancellationToken cancellationToken = default)
    {
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await ConnectCoreAsync(join, cancellationToken).ConfigureAwait(false); }
        finally { _connectionGate.Release(); }
    }

    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    private async Task ConnectCoreAsync(JoinCallResponse join, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(join);

        if (string.IsNullOrWhiteSpace(join.Token))
        {
            throw new InvalidOperationException("通话令牌为空，无法连接媒体服务器");
        }

        var url = NormalizeLiveKitUrl(join.Endpoint);
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException("通话 endpoint 为空，请确认服务端返回 LiveKit 地址");
        }

        await DisconnectCoreAsync().ConfigureAwait(false);

        IsConnecting = true;
        IsReconnecting = false;
        ConnectionQualityText = "连接中";
        StatusText = "正在连接媒体…";
        RaiseState();

        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _sessionCts.Token;
        _uiQueue = DispatcherQueue.GetForCurrentThread() ?? App.DispatcherQueue;

        var room = new Room();
        room.ParticipantConnected += OnParticipantConnected;
        room.ParticipantDisconnected += OnParticipantDisconnected;
        room.TrackSubscribed += OnTrackSubscribed;
        room.TrackUnsubscribed += OnTrackUnsubscribed;
        room.Disconnected += OnRoomDisconnected;
        room.ConnectionQualityChanged += OnConnectionQualityChanged;
        room.Reconnecting += OnRoomReconnecting;
        room.Reconnected += OnRoomReconnected;

        try
        {
            await room.ConnectAsync(url, join.Token!, new RoomOptions
            {
                AutoSubscribe = true,
                AdaptiveStream = true,
            }, ct).ConfigureAwait(false);

            _room = room;
            RoomName = room.Name ?? join.RoomName ?? join.RoomTitle;
            IsConnected = true;
            IsConnecting = false;
            StatusText = $"通话中 · {RoomName ?? "房间"}";
            RaiseState();

            await StartMicrophoneAsync(ct).ConfigureAwait(false);

            RefreshParticipants();
            RaiseParticipants();
        }
        catch
        {
            IsConnecting = false;
            IsConnected = false;
            StatusText = "媒体连接失败";
            ConnectionQualityText = "失败";
            RaiseState();

            // `_room` is only assigned on success, so TeardownMediaAsync never sees this
            // instance — release the half-open room (native FFI handles) right here.
            DetachRoomHandlers(room);
            try
            {
                await room.DisconnectAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            try
            {
                room.Dispose();
            }
            catch
            {
                // ignore
            }

            await TeardownMediaAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        try { _sessionCts?.Cancel(); } catch (ObjectDisposedException) { }
        await _connectionGate.WaitAsync().ConfigureAwait(false);
        try { await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _connectionGate.Release(); }
    }

    private async Task DisconnectCoreAsync()
    {
        try
        {
            _sessionCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        await TeardownMediaAsync().ConfigureAwait(false);

        IsConnected = false;
        IsConnecting = false;
        IsReconnecting = false;
        _micEnabled = true;
        _cameraEnabled = false;
        _screenEnabled = false;
        _sidetoneEnabled = false;
        RoomName = null;
        StatusText = "未加入通话";
        ConnectionQualityText = "未知";
        LocalVideo = null;
        FocusedRemoteVideo = null;
        _focusedIdentity = null;
        lock (_gate)
        {
            _participants.Clear();
        }

        EnqueueUi(ClearVideoTiles, ReleaseVideoTileResourcesFallback);

        RaiseState();
        RaiseParticipants();
        RaiseVideo();
    }

    public async Task SetMicEnabledAsync(bool enabled)
    {
        if (enabled && IsConnected && _localAudioTrack is null)
        {
            var started = await TryStartMicrophoneCoreAsync(_sessionCts?.Token ?? CancellationToken.None, reportToastOnFailure: false)
                .ConfigureAwait(false);
            if (!started)
            {
                RefreshParticipants();
                RaiseParticipants();
                return;
            }
        }

        _micEnabled = enabled;
        try
        {
            if (_localAudioTrack is not null)
            {
                if (enabled)
                {
                    if (_mic is null)
                    {
                        StartWaveIn();
                    }

                    _localAudioTrack.Unmute();
                }
                else
                {
                    _localAudioTrack.Mute();
                    LocalMicRmsLevel = 0f;
                }
            }
        }
        catch (Exception ex)
        {
            _micEnabled = false;
            LocalMicRmsLevel = 0f;
            StatusText = "麦克风切换失败：" + ex.Message;
            RaiseState();
            RefreshParticipants();
            RaiseParticipants();
            return;
        }

        StatusText = enabled ? "麦克风已开" : "麦克风已关";
        RaiseState();
        RefreshParticipants();
        RaiseParticipants();
    }

    public async Task SetCameraEnabledAsync(bool enabled)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("尚未加入通话");
        }

        if (enabled == _cameraEnabled)
        {
            return;
        }

        if (enabled)
        {
            if (_screenEnabled)
            {
                await SetScreenShareEnabledAsync(false).ConfigureAwait(false);
            }

            await StartCameraAsync(_sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            _cameraEnabled = true;
            StatusText = "摄像头已开";
        }
        else
        {
            await StopCameraAsync().ConfigureAwait(false);
            _cameraEnabled = false;
            LocalVideo = null;
            RemoveTile("local:camera");
            RaiseVideo();
            StatusText = "摄像头已关";
        }

        RaiseState();
        RefreshParticipants();
        RaiseParticipants();
    }

    public async Task SetScreenShareEnabledAsync(bool enabled)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("尚未加入通话");
        }

        if (enabled == _screenEnabled)
        {
            return;
        }

        if (enabled)
        {
            if (_cameraEnabled)
            {
                await SetCameraEnabledAsync(false).ConfigureAwait(false);
            }

            await StartScreenShareAsync(_sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            _screenEnabled = true;
            StatusText = "屏幕共享已开";
        }
        else
        {
            await StopScreenShareAsync().ConfigureAwait(false);
            _screenEnabled = false;
            RemoveTile("local:screen");
            StatusText = "屏幕共享已关";
        }

        RaiseState();
        RefreshParticipants();
        RaiseParticipants();
    }

    public async Task SetSidetoneEnabledAsync(bool enabled)
    {
        _sidetoneEnabled = enabled;
        if (enabled)
        {
            EnsureSidetonePlayback();
            StatusText = "耳返已开（注意啸叫）";
        }
        else
        {
            StopSidetonePlayback();
            StatusText = "耳返已关";
        }

        RaiseState();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task SelectMicrophoneAsync(int deviceIndex)
    {
        if (deviceIndex < 0 || deviceIndex >= _mics.Count)
        {
            return;
        }

        _micDeviceIndex = _mics[deviceIndex].Index;
        if (IsConnected)
        {
            if (_localAudioTrack is not null)
            {
                await RestartMicrophoneAsync().ConfigureAwait(false);
            }
            else if (_micEnabled)
            {
                await TryStartMicrophoneCoreAsync(_sessionCts?.Token ?? CancellationToken.None, reportToastOnFailure: false)
                    .ConfigureAwait(false);
            }
        }

        StatusText = "麦克风：" + _mics[deviceIndex].Name;
        RaiseState();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SelectSpeakerAsync(int deviceIndex)
    {
        if (deviceIndex < 0 || deviceIndex >= _speakers.Count)
        {
            return;
        }

        _speakerDeviceIndex = _speakers[deviceIndex].Index;
        foreach (var sink in _audioSinks.Values)
        {
            sink.SetDevice(_speakerDeviceIndex);
        }

        if (_sidetoneEnabled)
        {
            StopSidetonePlayback();
            EnsureSidetonePlayback();
        }

        StatusText = "扬声器：" + _speakers[deviceIndex].Name;
        RaiseState();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task SelectCameraAsync(int deviceIndex)
    {
        if (deviceIndex < 0 || deviceIndex >= _cameraIds.Count)
        {
            return;
        }

        _cameraDeviceId = _cameraIds[deviceIndex];
        if (_cameraEnabled)
        {
            await StopCameraAsync().ConfigureAwait(false);
            await StartCameraAsync(_sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }

        StatusText = "摄像头：" + _cameras[deviceIndex].Name;
        RaiseState();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetFocusedIdentity(string? identity)
    {
        _focusedIdentity = identity;
        EnqueueUi(() =>
        {
            foreach (var t in VideoTiles)
            {
                t.IsFocused = !string.IsNullOrEmpty(identity)
                              && string.Equals(t.Identity, identity, StringComparison.Ordinal);
            }

            if (!string.IsNullOrEmpty(identity)
                && _tilesByKey.TryGetValue(TileKey(identity!, isLocal: false, screen: false), out var tile)
                && tile.Bitmap is not null)
            {
                FocusedRemoteVideo = tile.Bitmap;
            }
            else
            {
                // first remote non-local
                FocusedRemoteVideo = VideoTiles.FirstOrDefault(t => !t.IsLocal)?.Bitmap;
            }

            RaiseVideo();
        });
    }

    public void SetVideoPreviewVisible(bool visible)
    {
        _videoPreviewVisible = visible;
    }

    private CanvasDevice GetOrCreateVideoCanvasDevice()
    {
        var existing = _videoCanvasDevice;
        if (existing is not null) return existing;

        lock (_canvasDeviceGate)
        {
            if (_videoCanvasDevice is null)
            {
                var device = new CanvasDevice();
                device.DeviceLost += OnVideoCanvasDeviceLost;
                _videoCanvasDevice = device;
            }

            return _videoCanvasDevice;
        }
    }

    private void OnVideoCanvasDeviceLost(CanvasDevice sender, object args)
    {
        lock (_canvasDeviceGate)
        {
            if (ReferenceEquals(_videoCanvasDevice, sender))
            {
                sender.DeviceLost -= OnVideoCanvasDeviceLost;
                _videoCanvasDevice = null;
            }
        }

        foreach (var state in _frameStates.Values)
        {
            state.ResetGpuBitmap();
        }

        EnqueueUi(() =>
        {
            foreach (var tile in VideoTiles)
            {
                tile.GpuSurface = null;
                tile.SurfaceWidth = 0;
                tile.SurfaceHeight = 0;
                tile.Bitmap = null;
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
        CanvasDevice? deviceToDispose;
        lock (_canvasDeviceGate)
        {
            deviceToDispose = _videoCanvasDevice;
            _videoCanvasDevice = null;
        }

        if (deviceToDispose is not null)
        {
            deviceToDispose.DeviceLost -= OnVideoCanvasDeviceLost;
            deviceToDispose.Dispose();
        }
    }

    // —— Media setup ——

    private async Task StartMicrophoneAsync(CancellationToken cancellationToken)
    {
        await TryStartMicrophoneCoreAsync(cancellationToken, reportToastOnFailure: true).ConfigureAwait(false);
    }

    private async Task<bool> TryStartMicrophoneCoreAsync(CancellationToken cancellationToken, bool reportToastOnFailure)
    {
        if (_room?.LocalParticipant is null)
        {
            return false;
        }

        try
        {
            StartWaveIn();
            _audioSource = new AudioSource(SampleRate, Channels);
            _localAudioTrack = LocalAudioTrack.Create("microphone", _audioSource);
            await _room.LocalParticipant.PublishTrackAsync(
                _localAudioTrack,
                new TrackPublishOptions { Source = TrackSource.SourceMicrophone },
                cancellationToken).ConfigureAwait(false);
            _micEnabled = true;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupFailedMicrophoneSetup();
            throw;
        }
        catch (Exception ex)
        {
            // Non-fatal: missing mic hardware or denied privacy permission degrades to listen-only.
            CleanupFailedMicrophoneSetup();
            _micEnabled = false;
            LocalMicRmsLevel = 0f;
            StatusText = $"通话中 · {RoomName ?? "房间"}（麦克风不可用：{ex.Message}，已切换为仅收听）";
            if (reportToastOnFailure)
            {
                _toast?.Warning("麦克风无法启动，已自动切换为静音收听模式");
            }

            RaiseState();
            return false;
        }
    }

    private void CleanupFailedMicrophoneSetup()
    {
        if (_mic is not null)
        {
            try
            {
                _mic.DataAvailable -= OnMicData;
                _mic.StopRecording();
            }
            catch
            {
                // ignore
            }

            try { _mic.Dispose(); } catch { }
            _mic = null;
        }

        _micFrameA = null;
        _micFrameB = null;
        Interlocked.Exchange(ref _micCaptureInFlight, 0);

        if (_localAudioTrack is not null)
        {
            try { _localAudioTrack.Dispose(); } catch { }
            _localAudioTrack = null;
        }

        if (_audioSource is not null)
        {
            try { _audioSource.Dispose(); } catch { }
            _audioSource = null;
        }
    }

    private async Task RestartMicrophoneAsync()
    {
        if (_mic is not null)
        {
            try
            {
                _mic.DataAvailable -= OnMicData;
                _mic.StopRecording();
            }
            catch
            {
                // ignore
            }

            _mic.Dispose();
            _mic = null;
            _micFrameA = null;
            _micFrameB = null;
            LocalMicRmsLevel = 0f;
        }

        try
        {
            StartWaveIn();
        }
        catch (Exception ex)
        {
            _micEnabled = false;
            try { _localAudioTrack?.Mute(); } catch { }
            StatusText = "切换麦克风失败：" + ex.Message;
            RaiseState();
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void StartWaveIn()
    {
        if (WaveIn.DeviceCount <= 0)
        {
            throw new InvalidOperationException("未检测到录音设备");
        }

        var format = new WaveFormat(SampleRate, 16, Channels);
        var waveIn = new WaveInEvent
        {
            WaveFormat = format,
            BufferMilliseconds = 20,
            DeviceNumber = _micDeviceIndex >= 0 && _micDeviceIndex < WaveIn.DeviceCount ? _micDeviceIndex : 0,
        };
        waveIn.DataAvailable += OnMicData;
        try
        {
            waveIn.StartRecording();
            _mic = waveIn;
        }
        catch
        {
            waveIn.DataAvailable -= OnMicData;
            try { waveIn.Dispose(); } catch { }
            throw;
        }
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        if (_sidetoneEnabled && _sidetoneBuffer is not null)
        {
            try
            {
                // Quiet sidetone to reduce feedback (zero-allocation + SIMD Vector<short>).
                var byteCount = e.BytesRecorded & ~1;
                if (byteCount > 0)
                {
                    if (_sidetoneScratch.Length < byteCount)
                    {
                        _sidetoneScratch = new byte[byteCount];
                    }

                    PcmAudioSimd.AttenuatePcm16BySixth(
                        e.Buffer.AsSpan(0, byteCount),
                        _sidetoneScratch.AsSpan(0, byteCount));
                    _sidetoneBuffer.AddSamples(_sidetoneScratch, 0, byteCount);
                }
            }
            catch
            {
                // ignore
            }
        }

        var source = _audioSource;
        if (!_micEnabled || source is null)
        {
            LocalMicRmsLevel = 0f;
            return;
        }

        try
        {
            var byteCount = e.BytesRecorded & ~1;
            var sampleCount = byteCount / 2;
            var samplesPerChannel = sampleCount / Channels;
            if (samplesPerChannel <= 0)
            {
                return;
            }

            var pcmSamples = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, byteCount));
            LocalMicRmsLevel = PcmAudioSimd.ComputeRmsLevelPcm16(pcmSamples);

            // Non-blocking latest-wins dispatch with double-buffered preallocated AudioFrames:
            // never block the WinMM audio driver thread and never overwrite the buffer currently
            // being transmitted across LiveKit's async FFI boundary.
            if (Interlocked.CompareExchange(ref _micCaptureInFlight, 1, 0) != 0)
            {
                return;
            }

            var useA = _useMicFrameA;
            _useMicFrameA = !useA;
            var frame = useA ? _micFrameA : _micFrameB;
            if (frame is null
                || frame.SamplesPerChannel != samplesPerChannel
                || frame.NumChannels != Channels
                || frame.SampleRate != SampleRate)
            {
                frame = AudioFrame.Create(SampleRate, Channels, samplesPerChannel);
                if (useA) _micFrameA = frame;
                else _micFrameB = frame;
            }

            pcmSamples.CopyTo(frame.DataMutable);
            _ = PumpMicFrameAsync(source, frame);
        }
        catch
        {
            Interlocked.Exchange(ref _micCaptureInFlight, 0);
        }
    }

    private async Task PumpMicFrameAsync(AudioSource source, AudioFrame frame)
    {
        try
        {
            await source.CaptureFrameAsync(frame, _sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Drop frame if source was closed or call ended mid-capture.
        }
        finally
        {
            Interlocked.Exchange(ref _micCaptureInFlight, 0);
        }
    }

    private void EnsureSidetonePlayback()
    {
        if (_sidetoneOut is not null)
        {
            return;
        }

        _sidetoneBuffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromMilliseconds(300),
        };
        _sidetoneOut = new WaveOutEvent
        {
            DesiredLatency = 80,
            DeviceNumber = _speakerDeviceIndex >= 0 ? _speakerDeviceIndex : 0,
        };
        _sidetoneOut.Init(_sidetoneBuffer);
        _sidetoneOut.Play();
    }

    private void StopSidetonePlayback()
    {
        try
        {
            _sidetoneOut?.Stop();
        }
        catch
        {
            // ignore
        }

        _sidetoneOut?.Dispose();
        _sidetoneOut = null;
        _sidetoneBuffer = null;
    }

    private async Task StartCameraAsync(CancellationToken cancellationToken)
    {
        if (_room?.LocalParticipant is null)
        {
            return;
        }

        const int width = 640;
        const int height = 360;

        try
        {
            _videoSource = new VideoSource(width, height);
            _localVideoTrack = LocalVideoTrack.Create("camera", _videoSource);
            await _room.LocalParticipant.PublishTrackAsync(
                _localVideoTrack,
                new TrackPublishOptions { Source = TrackSource.SourceCamera },
                cancellationToken).ConfigureAwait(false);

            _mediaCapture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            };
            if (!string.IsNullOrEmpty(_cameraDeviceId))
            {
                settings.VideoDeviceId = _cameraDeviceId;
            }

            try
            {
                await _mediaCapture.InitializeAsync(settings);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法打开摄像头：" + ex.Message, ex);
            }

            MediaFrameSource? colorSource = null;
            foreach (var kv in _mediaCapture.FrameSources)
            {
                if (kv.Value.Info.SourceKind == MediaFrameSourceKind.Color)
                {
                    colorSource = kv.Value;
                    break;
                }
            }

            if (colorSource is null)
            {
                throw new InvalidOperationException("未找到摄像头彩色帧源");
            }

            var preferredFormat = SelectBestCameraFormat(colorSource.SupportedFormats, width, height);
            string? subtype = null;
            if (preferredFormat is not null)
            {
                try
                {
                    await colorSource.SetFormatAsync(preferredFormat);
                    if (IsBgra8Subtype(preferredFormat.Subtype))
                    {
                        subtype = preferredFormat.Subtype;
                    }
                }
                catch
                {
                    // Fall back to default camera format if driver rejects format switch.
                }
            }

            _frameReader = await _mediaCapture.CreateFrameReaderAsync(
                colorSource,
                subtype ?? MediaEncodingSubtypes.Bgra8);
            _frameReader.FrameArrived += OnCameraFrameArrived;
            var status = await _frameReader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                throw new InvalidOperationException("摄像头帧读取启动失败：" + status);
            }
        }
        catch
        {
            // Any failure past the first allocation must release whatever was already
            // created or published; fields left populated would make the next retry
            // overwrite live native pipelines instead of tearing them down first.
            try
            {
                await StopCameraAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            throw;
        }
    }

    private void OnCameraFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_videoSource is null || !_cameraEnabled)
        {
            return;
        }

        try
        {
            using var frameRef = sender.TryAcquireLatestFrame();
            var sb = frameRef?.VideoMediaFrame?.SoftwareBitmap;
            if (sb is null)
            {
                return;
            }

            // Only convert when the camera didn't deliver BGRA directly — no defensive
            // copy is needed since the bitmap stays valid for the whole handler.
            // Either way it must be disposed explicitly below: the system keeps a strong
            // reference to SoftwareBitmap accessed via VideoMediaFrame, so disposing
            // frameRef alone never releases it and the frame pool eventually stalls.
            SoftwareBitmap? converted = null;
            var bgra = sb;
            // Camera frames are opaque (BitmapAlphaMode.Ignore or Premultiplied); skip CPU conversion when already Bgra8.
            if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8
                || (sb.BitmapAlphaMode != BitmapAlphaMode.Premultiplied && sb.BitmapAlphaMode != BitmapAlphaMode.Ignore))
            {
                converted = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                bgra = converted;
            }

            try
            {
                var w = bgra.PixelWidth;
                var h = bgra.PixelHeight;
                var needed = w * h * 4;
                if (needed <= 0)
                {
                    return;
                }

                const string key = "local:camera";
                var state = _frameStates.GetOrAdd(key, static _ => new TileFrameState());
                var scratch = state.GetWriteBuffer(needed, out var writeSlice);
                bgra.CopyToBuffer(writeSlice);
                _videoSource.CaptureFrame(state.GetReusableVideoFrame(w, h, scratch));

                // Pause local GPU preview uploads & UI blits when call panel is closed or hidden.
                if (!_videoPreviewVisible)
                {
                    return;
                }

                // Latest-wins: skip preview GPU upload & UI blit while a previous one is still queued.
                if (Interlocked.CompareExchange(ref state.UiPending, 1, 0) != 0)
                {
                    return;
                }

                // Upload CPU pixels → GPU CanvasBitmap on the camera thread (zero UI-thread pixel upload).
                var device = GetOrCreateVideoCanvasDevice();
                if (!state.UploadFrame(device, writeSlice, w, h))
                {
                    Interlocked.Exchange(ref state.UiPending, 0);
                    return;
                }

                EnqueueUi(() =>
                {
                    try
                    {
                        if (!_videoPreviewVisible) return;
                        var tile = UpsertTile(key, "我", isLocal: true, screen: false);
                        PresentUploadedFrame(tile, state, device, w, h);
                        var previousLocal = LocalVideo;
                        LocalVideo = tile.Bitmap;
                        if (!ReferenceEquals(previousLocal, LocalVideo))
                        {
                            RaiseVideo();
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                    finally
                    {
                        Interlocked.Exchange(ref state.UiPending, 0);
                    }
                }, state.ClearPendingAction);
            }
            finally
            {
                converted?.Dispose();
                sb.Dispose();
            }
        }
        catch
        {
            // drop
        }
    }

    private async Task StopCameraAsync()
    {
        if (_frameReader is not null)
        {
            try
            {
                _frameReader.FrameArrived -= OnCameraFrameArrived;
                await _frameReader.StopAsync();
            }
            catch
            {
                // ignore
            }

            _frameReader.Dispose();
            _frameReader = null;
        }

        if (_mediaCapture is not null)
        {
            _mediaCapture.Dispose();
            _mediaCapture = null;
        }

        if (_room?.LocalParticipant is not null && _localVideoTrack?.Sid is { } sid)
        {
            try
            {
                await _room.LocalParticipant.UnpublishTrackAsync(sid).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (_localVideoTrack is not null)
        {
            try { _localVideoTrack.Dispose(); } catch { }
            _localVideoTrack = null;
        }

        _videoSource?.Dispose();
        _videoSource = null;
    }

    private async Task StartScreenShareAsync(CancellationToken cancellationToken)
    {
        if (_room?.LocalParticipant is null)
        {
            return;
        }

        const int width = 960;
        const int height = 540;
        try
        {
            _screenSource = new VideoSource(width, height);
            _screenTrack = LocalVideoTrack.Create("screen", _screenSource);
            await _room.LocalParticipant.PublishTrackAsync(
                _screenTrack,
                new TrackPublishOptions { Source = TrackSource.SourceScreenshare },
                cancellationToken).ConfigureAwait(false);

            _screenPublisher = new ScreenCapturePublisher(_screenSource, width, height);
            await _screenPublisher.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            // Same rationale as the camera start: release partially-created state so a
            // retry cannot overwrite live native resources or orphan a published track.
            try
            {
                await StopScreenShareAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            throw;
        }

        EnqueueUi(() =>
        {
            UpsertTile("local:screen", "我 · 屏幕", isLocal: true, screen: true);
        });
    }

    private async Task StopScreenShareAsync()
    {
        if (_screenPublisher is not null)
        {
            await _screenPublisher.DisposeAsync().ConfigureAwait(false);
            _screenPublisher = null;
        }

        if (_room?.LocalParticipant is not null && _screenTrack?.Sid is { } sid)
        {
            try
            {
                await _room.LocalParticipant.UnpublishTrackAsync(sid).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (_screenTrack is not null)
        {
            try { _screenTrack.Dispose(); } catch { }
            _screenTrack = null;
        }

        _screenSource?.Dispose();
        _screenSource = null;
    }

    // —— Remote media ——

    private static string ResolveRemoteTrackKey(
        RemoteTrackPublication? publication,
        Track? track,
        string identity,
        bool isScreen)
    {
        if (!string.IsNullOrWhiteSpace(publication?.Sid))
        {
            return publication.Sid;
        }

        if (!string.IsNullOrWhiteSpace(track?.Sid))
        {
            return track.Sid;
        }

        var kind = track is RemoteAudioTrack ? "audio" : isScreen ? "screen" : "camera";
        return $"{identity}:{kind}";
    }

    private void OnTrackSubscribed(object? sender, TrackSubscribedEventArgs e)
    {
        try
        {
            var identity = e.Participant?.Identity ?? "remote";
            var isScreen = e.Publication?.Source == TrackSource.SourceScreenshare;
            var trackKey = ResolveRemoteTrackKey(e.Publication, e.Track, identity, isScreen);
            if (e.Track is RemoteAudioTrack audioTrack)
            {
                StartRemoteAudio(audioTrack, trackKey, identity);
            }
            else if (e.Track is RemoteVideoTrack videoTrack)
            {
                var name = e.Participant?.Name ?? identity;
                StartRemoteVideo(videoTrack, trackKey, identity, name, isScreen);
            }

            RefreshParticipants();
            RaiseParticipants();
        }
        catch (Exception ex)
        {
            StatusText = "订阅媒体失败：" + ex.Message;
            RaiseState();
        }
    }

    private void OnTrackUnsubscribed(object? sender, TrackSubscribedEventArgs e)
    {
        try
        {
            var identity = e.Participant?.Identity ?? "remote";
            var isScreen = e.Publication?.Source == TrackSource.SourceScreenshare;
            var trackKey = ResolveRemoteTrackKey(e.Publication, e.Track, identity, isScreen);

            if (e.Track is RemoteAudioTrack)
            {
                if (!_audioSinks.TryRemove(trackKey, out var sink))
                {
                    var fallbackKey = _audioSinks
                        .FirstOrDefault(kv => ReferenceEquals(kv.Value.Track, e.Track))
                        .Key;
                    if (!string.IsNullOrEmpty(fallbackKey))
                    {
                        _audioSinks.TryRemove(fallbackKey, out sink);
                    }
                }

                sink?.Dispose();
            }
            else
            {
                string? removedTileKey = null;
                if (_videoLoops.TryRemove(trackKey, out var sub))
                {
                    CancelAndDisposeSubscription(sub);
                    removedTileKey = sub.TileKey;
                }
                else
                {
                    var fallbackKey = _videoLoops
                        .FirstOrDefault(kv => ReferenceEquals(kv.Value.Track, e.Track))
                        .Key;
                    if (!string.IsNullOrEmpty(fallbackKey) && _videoLoops.TryRemove(fallbackKey, out sub))
                    {
                        CancelAndDisposeSubscription(sub);
                        removedTileKey = sub.TileKey;
                    }
                }

                removedTileKey ??= !string.IsNullOrEmpty(e.Participant?.Identity)
                    ? TileKey(e.Participant!.Identity!, isLocal: false, screen: isScreen)
                    : null;

                if (!string.IsNullOrEmpty(removedTileKey))
                {
                    RemoveTile(removedTileKey!);
                }
            }

            RefreshParticipants();
            RaiseParticipants();
        }
        catch
        {
            // ignore
        }
    }

    private static void CancelAndDisposeSubscription(RemoteVideoSubscription sub)
    {
        try { sub.Cts.Cancel(); } catch { }
        try { sub.Cts.Dispose(); } catch { }
    }

    private void StartRemoteAudio(RemoteAudioTrack track, string trackKey, string identity)
    {
        if (_audioSinks.ContainsKey(trackKey))
        {
            return;
        }

        var sink = new RemoteAudioSink(track, identity, SampleRate, Channels, _speakerDeviceIndex);
        if (_audioSinks.TryAdd(trackKey, sink))
        {
            sink.Start();
        }
        else
        {
            sink.Dispose();
        }
    }

    private void StartRemoteVideo(
        RemoteVideoTrack track,
        string trackKey,
        string identity,
        string displayName,
        bool isScreen)
    {
        if (_videoLoops.ContainsKey(trackKey))
        {
            return;
        }

        var key = TileKey(identity, isLocal: false, screen: isScreen);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(
            _sessionCts?.Token ?? CancellationToken.None);
        var subscription = new RemoteVideoSubscription(cts, key, track, identity);
        if (!_videoLoops.TryAdd(trackKey, subscription))
        {
            cts.Dispose();
            return;
        }

        EnqueueUi(() => UpsertTile(key, displayName + (isScreen ? " · 屏幕" : string.Empty), isLocal: false, screen: isScreen));

        _ = PumpRemoteFramesAsync();

        async Task PumpRemoteFramesAsync()
        {
            try
            {
                // Bgra straight from the track: WriteableBitmap's native layout, no swizzle.
                using var stream = VideoStream.FromTrack(track, VideoBufferType.Bgra);
                await foreach (var evt in stream.WithCancellation(cts.Token))
                {
                    var frame = evt.Frame;
                    if (frame is null)
                    {
                        continue;
                    }

                    var w = frame.Width;
                    var h = frame.Height;
                    var needed = w * h * 4;
                    if (needed <= 0)
                    {
                        continue;
                    }

                    // Skip CPU copy, GPU upload, and UI dispatch when the call video panel is hidden.
                    if (!_videoPreviewVisible)
                    {
                        continue;
                    }

                    var state = _frameStates.GetOrAdd(key, static _ => new TileFrameState());
                    // Latest-wins: UI still busy with the previous frame → drop this one
                    // before spending a copy on it. Prevents unbounded DispatcherQueue growth.
                    if (Interlocked.CompareExchange(ref state.UiPending, 1, 0) != 0)
                    {
                        continue;
                    }

                    try
                    {
                        var span = frame.DataBytes;
                        if (span.Length < needed)
                        {
                            Interlocked.Exchange(ref state.UiPending, 0);
                            continue;
                        }

                        var buf = state.GetWriteBuffer(needed, out var writeSlice);
                        span[..needed].CopyTo(buf);

                        // Upload CPU pixels → GPU texture on the decode thread so the UI thread
                        // only performs a lightweight GPU-to-GPU blit onto the CanvasImageSource.
                        var device = GetOrCreateVideoCanvasDevice();
                        if (!state.UploadFrame(device, writeSlice, w, h))
                        {
                            Interlocked.Exchange(ref state.UiPending, 0);
                            continue;
                        }

                        EnqueueUi(() =>
                        {
                            try
                            {
                                if (!_videoPreviewVisible) return;
                                if (!_tilesByKey.TryGetValue(key, out var tile))
                                {
                                    tile = UpsertTile(key, displayName, isLocal: false, screen: isScreen);
                                }

                                PresentUploadedFrame(tile, state, device, w, h);
                                if (tile.Bitmap is null) return;

                                var previousFocused = FocusedRemoteVideo;
                                if (_focusedIdentity is null
                                    || string.Equals(_focusedIdentity, identity, StringComparison.Ordinal))
                                {
                                    _focusedIdentity ??= identity;
                                    FocusedRemoteVideo = tile.Bitmap;
                                    tile.IsFocused = true;
                                }

                                // CanvasImageSource redraws in place; only notify bindings when the
                                // ImageSource reference actually changed (first frame / resize / focus switch).
                                if (!ReferenceEquals(previousFocused, FocusedRemoteVideo))
                                {
                                    RaiseVideo();
                                }
                            }
                            catch
                            {
                                // ignore
                            }
                            finally
                            {
                                Interlocked.Exchange(ref state.UiPending, 0);
                            }
                        }, state.ClearPendingAction);
                    }
                    catch
                    {
                        Interlocked.Exchange(ref state.UiPending, 0);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // expected
            }
            catch
            {
                // ended
            }
            finally
            {
                if (_videoLoops.TryRemove(new KeyValuePair<string, RemoteVideoSubscription>(trackKey, subscription)))
                {
                    try { subscription.Cts.Dispose(); } catch { }
                }
            }
        }
    }

    private void OnParticipantConnected(object? sender, Participant participant)
    {
        RefreshParticipants();
        RaiseParticipants();
    }

    private void OnParticipantDisconnected(object? sender, Participant participant)
    {
        if (participant.Identity is { } id)
        {
            foreach (var kv in _audioSinks.ToArray())
            {
                if (string.Equals(kv.Value.Identity, id, StringComparison.Ordinal)
                    && _audioSinks.TryRemove(kv.Key, out var sink))
                {
                    sink.Dispose();
                }
            }

            foreach (var kv in _videoLoops.ToArray())
            {
                if (string.Equals(kv.Value.Identity, id, StringComparison.Ordinal)
                    && _videoLoops.TryRemove(kv.Key, out var sub))
                {
                    CancelAndDisposeSubscription(sub);
                }
            }

            RemoveTile(TileKey(id, false, false));
            RemoveTile(TileKey(id, false, true));
            _qualityByIdentity.TryRemove(id, out _);
        }

        RefreshParticipants();
        RaiseParticipants();
    }

    private void OnConnectionQualityChanged(object? sender, ConnectionQualityChangedEventArgs e)
    {
        var identity = e.Participant?.Identity ?? "local";
        var q = MapQuality(e.Quality);
        if (_qualityByIdentity.TryGetValue(identity, out var previousQuality)
            && string.Equals(previousQuality, q, StringComparison.Ordinal))
        {
            return;
        }

        _qualityByIdentity[identity] = q;

        if (e.Participant is LocalParticipant || string.Equals(identity, _room?.LocalParticipant?.Identity, StringComparison.Ordinal))
        {
            ConnectionQualityText = q;
            if (q is "差" or "丢失")
            {
                StatusText = $"弱网：连接质量{q}";
            }
        }

        EnqueueUi(() =>
        {
            foreach (var t in VideoTiles)
            {
                if (string.Equals(t.Identity, identity, StringComparison.Ordinal)
                    || (t.IsLocal && e.Participant is LocalParticipant))
                {
                    t.QualityText = q;
                }
            }
        });

        RaiseState();
        RefreshParticipants();
        RaiseParticipants();
    }

    private static string MapQuality(ConnectionQuality quality) => quality switch
    {
        ConnectionQuality.QualityExcellent => "优",
        ConnectionQuality.QualityGood => "良",
        ConnectionQuality.QualityPoor => "差",
        ConnectionQuality.QualityLost => "丢失",
        _ => "未知",
    };

    private void OnRoomDisconnected(object? sender, DisconnectReason e)
    {
        if (!ReferenceEquals(sender, _room)) return;
        IsConnected = false;
        StatusText = "通话已断开：" + e;
        ConnectionQualityText = "断开";
        RaiseState();
        _ = DisconnectAsync();
    }

    private void OnRoomReconnecting(object? sender, EventArgs e)
    {
        IsReconnecting = true;
        ConnectionQualityText = "重连中";
        StatusText = "弱网 / 媒体重连中…";
        RaiseState();
    }

    private void OnRoomReconnected(object? sender, EventArgs e)
    {
        IsReconnecting = false;
        StatusText = "媒体已重连";
        ConnectionQualityText = "已恢复";
        RaiseState();
    }

    private void DetachRoomHandlers(Room room)
    {
        room.ParticipantConnected -= OnParticipantConnected;
        room.ParticipantDisconnected -= OnParticipantDisconnected;
        room.TrackSubscribed -= OnTrackSubscribed;
        room.TrackUnsubscribed -= OnTrackUnsubscribed;
        room.Disconnected -= OnRoomDisconnected;
        room.ConnectionQualityChanged -= OnConnectionQualityChanged;
        room.Reconnecting -= OnRoomReconnecting;
        room.Reconnected -= OnRoomReconnected;
    }

    private void RefreshParticipants()
    {
        lock (_gate)
        {
            _participants.Clear();
            if (_room is null)
            {
                return;
            }

            if (_room.LocalParticipant is { } local)
            {
                _qualityByIdentity.TryGetValue(local.Identity ?? "me", out var q);
                _participants.Add(new RealtimeMediaParticipant
                {
                    Identity = local.Identity ?? "me",
                    Name = local.Name ?? "我",
                    IsLocal = true,
                    HasAudio = _micEnabled && _localAudioTrack is not null,
                    HasVideo = (_cameraEnabled && _localVideoTrack is not null) || _screenEnabled,
                    IsScreenShare = _screenEnabled,
                    QualityText = q ?? ConnectionQualityText,
                });
            }

            foreach (var remote in _room.RemoteParticipants.Values)
            {
                var pubs = remote.TrackPublications?.Values;
                var hasAudio = false;
                var hasVideo = false;
                var isScreen = false;
                if (pubs is not null)
                {
                    foreach (var p in pubs)
                    {
                        var kind = p.Track?.Kind;
                        var source = p.Source;
                        if (kind == TrackKind.KindAudio || source == TrackSource.SourceMicrophone)
                        {
                            hasAudio = true;
                        }

                        if (kind == TrackKind.KindVideo
                            || source is TrackSource.SourceCamera or TrackSource.SourceScreenshare)
                        {
                            hasVideo = true;
                        }

                        if (source == TrackSource.SourceScreenshare)
                        {
                            isScreen = true;
                        }
                    }
                }

                var id = remote.Identity ?? remote.Sid ?? "?";
                _qualityByIdentity.TryGetValue(id, out var q);
                _participants.Add(new RealtimeMediaParticipant
                {
                    Identity = id,
                    Name = remote.Name,
                    IsLocal = false,
                    HasAudio = hasAudio,
                    HasVideo = hasVideo,
                    IsScreenShare = isScreen,
                    QualityText = q,
                });
            }
        }
    }

    private CallVideoTile UpsertTile(string key, string displayName, bool isLocal, bool screen)
    {
        if (_tilesByKey.TryGetValue(key, out var existing))
        {
            existing.DisplayName = displayName;
            return existing;
        }

        var identity = key.Contains(':') ? key.Split(':')[^1] : key;
        if (key.StartsWith("local:", StringComparison.Ordinal))
        {
            identity = "local";
        }
        else if (key.StartsWith("remote:", StringComparison.Ordinal))
        {
            // remote:{identity} or remote:{identity}:screen
            var parts = key.Split(':');
            identity = parts.Length >= 2 ? parts[1] : key;
        }

        var tile = new CallVideoTile
        {
            Identity = identity,
            DisplayName = displayName,
            IsLocal = isLocal,
            IsScreenShare = screen,
        };
        _tilesByKey[key] = tile;
        VideoTiles.Add(tile);
        return tile;
    }

    private void RemoveTile(string key)
    {
        if (_frameStates.TryRemove(key, out var state))
        {
            state.Dispose();
        }

        EnqueueUi(() =>
        {
            if (_tilesByKey.Remove(key, out var tile))
            {
                var wasFocused = ReferenceEquals(FocusedRemoteVideo, tile.Bitmap)
                                 || (!string.IsNullOrEmpty(_focusedIdentity)
                                     && string.Equals(tile.Identity, _focusedIdentity, StringComparison.Ordinal));
                ReleaseTileResources(tile);
                VideoTiles.Remove(tile);
                if (wasFocused)
                {
                    var nextRemote = VideoTiles.FirstOrDefault(t => !t.IsLocal && t.Bitmap is not null);
                    _focusedIdentity = nextRemote?.Identity;
                    FocusedRemoteVideo = nextRemote?.Bitmap;
                    if (nextRemote is not null)
                    {
                        nextRemote.IsFocused = true;
                    }

                    RaiseVideo();
                }
            }
        }, () => ReleaseTileByKeyFallback(key));
    }

    private static string TileKey(string identity, bool isLocal, bool screen)
    {
        if (isLocal)
        {
            return screen ? "local:screen" : "local:camera";
        }

        return screen ? $"remote:{identity}:screen" : $"remote:{identity}";
    }

    private static bool IsBgra8Subtype(string? subtype)
        => string.Equals(subtype, MediaEncodingSubtypes.Bgra8, StringComparison.OrdinalIgnoreCase)
           || string.Equals(subtype, "BGRA8", StringComparison.OrdinalIgnoreCase);

    private static MediaFrameFormat? SelectBestCameraFormat(
        IReadOnlyList<MediaFrameFormat> formats,
        int targetWidth,
        int targetHeight)
    {
        MediaFrameFormat? best = null;
        var bestRank = int.MaxValue;
        long bestAreaDelta = long.MaxValue;
        double bestFpsPenalty = double.MaxValue;
        var targetArea = (long)targetWidth * targetHeight;

        for (var i = 0; i < formats.Count; i++)
        {
            var fmt = formats[i];
            var w = (int)(fmt.VideoFormat?.Width ?? 0);
            var h = (int)(fmt.VideoFormat?.Height ?? 0);
            if (w <= 0 || h <= 0) continue;

            var fps = fmt.FrameRate.Denominator > 0
                ? (double)fmt.FrameRate.Numerator / fmt.FrameRate.Denominator
                : 30.0;
            var meetsMinSize = w >= targetWidth && h >= targetHeight;
            var isBgra = IsBgra8Subtype(fmt.Subtype);
            var reasonableFps = fps >= 15.0 && fps <= 31.0;

            // Lower rank wins: prefer meeting 640x360, <=30fps, and native BGRA8 without picking 4K60.
            var rank = (meetsMinSize ? 0 : 4) + (reasonableFps ? 0 : 2) + (isBgra ? 0 : 1);
            var area = (long)w * h;
            var areaDelta = meetsMinSize ? area - targetArea : targetArea - area;
            var fpsPenalty = Math.Abs(fps - 30.0);

            if (rank < bestRank
                || (rank == bestRank && areaDelta < bestAreaDelta)
                || (rank == bestRank && areaDelta == bestAreaDelta && fpsPenalty < bestFpsPenalty))
            {
                best = fmt;
                bestRank = rank;
                bestAreaDelta = areaDelta;
                bestFpsPenalty = fpsPenalty;
            }
        }

        return best;
    }

    private static (int Width, int Height) FitPreviewSurfaceSize(int width, int height)
    {
        if (width <= MaxPreviewSurfaceWidth && height <= MaxPreviewSurfaceHeight)
        {
            return (width, height);
        }

        var scale = Math.Min(
            (double)MaxPreviewSurfaceWidth / width,
            (double)MaxPreviewSurfaceHeight / height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private void PresentUploadedFrame(CallVideoTile tile, TileFrameState state, CanvasDevice device, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Cap surface to panel preview dimensions so 1080p/4K remote streams never allocate 8–33 MB D2D surfaces.
        var (boundedWidth, boundedHeight) = FitPreviewSurfaceSize(width, height);

        // CanvasImageSource (Win2D for WinUI 3) has no deterministic Dispose API — the
        // D2D surface is reclaimed only via finalization. Keep the largest bounded surface seen
        // by this tile and scale subsequent smaller adaptive-resolution frames into it,
        // so resolution oscillation does not continuously allocate native surfaces.
        var surfaceArea = (long)tile.SurfaceWidth * tile.SurfaceHeight;
        var frameArea = (long)boundedWidth * boundedHeight;
        if (surfaceArea > frameArea * 2)
        {
            tile.SurfaceSmallFrameCount++;
        }
        else
        {
            tile.SurfaceSmallFrameCount = 0;
        }

        var shouldShrinkSurface = tile.SurfaceSmallFrameCount >= SurfaceShrinkAfterFrames;
        if (tile.GpuSurface is null
            || boundedWidth > tile.SurfaceWidth
            || boundedHeight > tile.SurfaceHeight
            || shouldShrinkSurface)
        {
            var surfaceWidth = shouldShrinkSurface ? boundedWidth : Math.Max(boundedWidth, tile.SurfaceWidth);
            var surfaceHeight = shouldShrinkSurface ? boundedHeight : Math.Max(boundedHeight, tile.SurfaceHeight);
            tile.Bitmap = null;
            tile.GpuSurface = null;
            tile.GpuSurface = new CanvasImageSource(device, surfaceWidth, surfaceHeight, 96);
            tile.SurfaceWidth = surfaceWidth;
            tile.SurfaceHeight = surfaceHeight;
            tile.SurfaceSmallFrameCount = 0;
            tile.Bitmap = tile.GpuSurface;
        }

        tile.FrameWidth = width;
        tile.FrameHeight = height;

        // GPU-to-GPU blit only (CPU→GPU pixel upload already completed on the background thread).
        state.DrawUploadedToSurface(tile.GpuSurface, tile.SurfaceWidth, tile.SurfaceHeight, width, height);
    }

    private async Task TeardownMediaAsync()
    {
        foreach (var kv in _videoLoops)
        {
            CancelAndDisposeSubscription(kv.Value);
        }

        _videoLoops.Clear();

        foreach (var kv in _audioSinks)
        {
            kv.Value.Dispose();
        }

        _audioSinks.Clear();
        _qualityByIdentity.Clear();
        foreach (var state in _frameStates.Values)
        {
            state.Dispose();
        }

        _frameStates.Clear();

        try
        {
            await StopCameraAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }

        try
        {
            await StopScreenShareAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }

        StopSidetonePlayback();

        if (_mic is not null)
        {
            try
            {
                _mic.DataAvailable -= OnMicData;
                _mic.StopRecording();
            }
            catch
            {
                // ignore
            }

            _mic.Dispose();
            _mic = null;
            _micFrameA = null;
            _micFrameB = null;
            Interlocked.Exchange(ref _micCaptureInFlight, 0);
            LocalMicRmsLevel = 0f;
        }

        if (_room?.LocalParticipant is not null && _localAudioTrack?.Sid is { } audioSid)
        {
            try
            {
                await _room.LocalParticipant.UnpublishTrackAsync(audioSid).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (_room is not null)
        {
            try
            {
                DetachRoomHandlers(_room);
                await _room.DisconnectAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            try
            {
                _room.Dispose();
            }
            catch
            {
                // ignore
            }

            _room = null;
        }

        if (_localAudioTrack is not null)
        {
            try { _localAudioTrack.Dispose(); } catch { }
            _localAudioTrack = null;
        }

        _audioSource?.Dispose();
        _audioSource = null;

        try
        {
            _sessionCts?.Dispose();
        }
        catch
        {
            // ignore
        }

        _sessionCts = null;
    }

    private bool EnqueueUi(Action action, Action? onEnqueueFailure = null)
    {
        var q = _uiQueue ?? App.DispatcherQueue;
        if (q is null)
        {
            try
            {
                action();
                return true;
            }
            catch
            {
                try
                {
                    onEnqueueFailure?.Invoke();
                }
                catch
                {
                    // no dispatcher is available; cleanup remains best effort
                }

                return false;
            }
        }

        if (q.TryEnqueue(() =>
        {
            try
            {
                action();
            }
            catch
            {
                // ignore
            }
        }))
        {
            return true;
        }

        try
        {
            onEnqueueFailure?.Invoke();
        }
        catch
        {
            // Queue shutdown is already in progress; cleanup remains best effort.
        }

        return false;
    }

    private void ClearVideoTiles()
    {
        foreach (var tile in VideoTiles)
        {
            ReleaseTileResources(tile);
        }

        VideoTiles.Clear();
        _tilesByKey.Clear();
    }

    private void ReleaseVideoTileResourcesFallback()
    {
        foreach (var tile in _tilesByKey.Values.ToArray())
        {
            ReleaseTileResourcesFallback(tile);
        }

        _tilesByKey.Clear();
    }

    private void ReleaseTileByKeyFallback(string key)
    {
        if (_tilesByKey.Remove(key, out var tile))
        {
            ReleaseTileResourcesFallback(tile);
        }
    }

    private static void ReleaseTileResources(CallVideoTile tile)
    {
        tile.Bitmap = null;
        tile.GpuBitmap?.Dispose();
        tile.GpuBitmap = null;
        // CanvasImageSource has no Dispose on WinUI 3; dropping the reference leaves
        // reclamation to finalization.
        tile.GpuSurface = null;
        tile.FrameWidth = 0;
        tile.FrameHeight = 0;
        tile.SurfaceWidth = 0;
        tile.SurfaceHeight = 0;
        tile.SurfaceSmallFrameCount = 0;
    }

    private static void ReleaseTileResourcesFallback(CallVideoTile tile)
    {
        // The dispatcher is gone, so XAML property notification may reject this thread.
        // Dispose every native resource independently and never let one failure prevent
        // cleanup of the remaining tiles.
        try
        {
            tile.GpuBitmap?.Dispose();
        }
        catch
        {
            // ignore
        }

        tile.GpuBitmap = null;
        tile.GpuSurface = null;
        tile.FrameWidth = 0;
        tile.FrameHeight = 0;
        tile.SurfaceWidth = 0;
        tile.SurfaceHeight = 0;
        tile.SurfaceSmallFrameCount = 0;
        try
        {
            tile.Bitmap = null;
        }
        catch
        {
            // The process/window is shutting down; no UI dispatcher remains.
        }
    }

    private void RaiseState() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void RaiseParticipants() => ParticipantsChanged?.Invoke(this, EventArgs.Empty);

    private void RaiseVideo() => VideoFrameUpdated?.Invoke(this, EventArgs.Empty);

    internal static string? NormalizeLiveKitUrl(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var u = endpoint.Trim();
        if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "wss://" + u["https://".Length..];
        }

        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "ws://" + u["http://".Length..];
        }

        return u;
    }

    /// <summary>
    /// Per-tile background GPU upload state. The producer writes pixels into one reusable
    /// scratch buffer and uploads straight to a free-threaded <see cref="CanvasBitmap"/> off
    /// the UI thread using an exact-length <c>IBuffer</c> slice, so the UI thread only runs a
    /// fast GPU-to-GPU blit. Combined with <see cref="UiPending"/>, steady-state allocations are zero.
    /// </summary>
    private sealed class TileFrameState : IDisposable
    {
        private const int ShrinkAfterFrames = 120;

        public int UiPending;
        public Action ClearPendingAction { get; }

        private readonly object _bitmapGate = new();
        private byte[]? _buffer;
        private Windows.Storage.Streams.IBuffer? _cachedSlice;
        private int _cachedSliceLength;
        private VideoFrame? _cachedVideoFrame;
        private int _cachedVideoFrameWidth;
        private int _cachedVideoFrameHeight;
        private byte[]? _cachedVideoFrameBuffer;
        private int _smallFrameCount;
        private CanvasBitmap? _gpuBitmap;
        private int _gpuWidth;
        private int _gpuHeight;
        private bool _disposed;

        public TileFrameState()
        {
            ClearPendingAction = () => Interlocked.Exchange(ref UiPending, 0);
        }

        public byte[] GetWriteBuffer(int needed, out Windows.Storage.Streams.IBuffer slice)
        {
            var currentCapacity = _buffer?.Length ?? 0;
            if (currentCapacity > (long)needed * 2)
            {
                _smallFrameCount++;
                if (_smallFrameCount >= ShrinkAfterFrames)
                {
                    _buffer = new byte[needed];
                    _cachedSlice = null;
                    _cachedVideoFrame = null;
                    _smallFrameCount = 0;
                }
            }
            else
            {
                _smallFrameCount = 0;
            }

            if (_buffer is null || _buffer.Length < needed)
            {
                _buffer = new byte[needed];
                _cachedSlice = null;
                _cachedVideoFrame = null;
            }

            if (_cachedSlice is null || _cachedSliceLength != needed)
            {
                _cachedSlice = _buffer.AsBuffer(0, needed);
                _cachedSliceLength = needed;
            }

            slice = _cachedSlice;
            return _buffer;
        }

        public VideoFrame GetReusableVideoFrame(int width, int height, byte[] buffer)
        {
            if (_cachedVideoFrame is null
                || _cachedVideoFrameWidth != width
                || _cachedVideoFrameHeight != height
                || !ReferenceEquals(_cachedVideoFrameBuffer, buffer))
            {
                _cachedVideoFrame = new VideoFrame(width, height, VideoBufferType.Bgra, buffer);
                _cachedVideoFrameWidth = width;
                _cachedVideoFrameHeight = height;
                _cachedVideoFrameBuffer = buffer;
            }

            return _cachedVideoFrame;
        }

        public bool UploadFrame(CanvasDevice device, Windows.Storage.Streams.IBuffer slice, int width, int height)
        {
            if (width <= 0 || height <= 0 || slice.Length == 0)
            {
                return false;
            }

            lock (_bitmapGate)
            {
                if (_disposed)
                {
                    return false;
                }

                if (_gpuBitmap is null || _gpuWidth != width || _gpuHeight != height || !ReferenceEquals(_gpuBitmap.Device, device))
                {
                    _gpuBitmap?.Dispose();
                    _gpuBitmap = CanvasBitmap.CreateFromBytes(
                        device,
                        slice,
                        width,
                        height,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    _gpuWidth = width;
                    _gpuHeight = height;
                }
                else
                {
                    _gpuBitmap.SetPixelBytes(slice);
                }

                return true;
            }
        }

        public void ResetGpuBitmap()
        {
            lock (_bitmapGate)
            {
                _gpuBitmap?.Dispose();
                _gpuBitmap = null;
                _gpuWidth = 0;
                _gpuHeight = 0;
            }
        }

        public void DrawUploadedToSurface(
            CanvasImageSource surface,
            int surfaceWidth,
            int surfaceHeight,
            int frameWidth,
            int frameHeight)
        {
            lock (_bitmapGate)
            {
                if (_disposed || _gpuBitmap is null || !ReferenceEquals(_gpuBitmap.Device, surface.Device))
                {
                    return;
                }

                using var drawing = surface.CreateDrawingSession(Microsoft.UI.Colors.Black);
                drawing.DrawImage(
                    _gpuBitmap,
                    new Windows.Foundation.Rect(0, 0, surfaceWidth, surfaceHeight),
                    new Windows.Foundation.Rect(0, 0, frameWidth, frameHeight));
            }
        }

        public void Dispose()
        {
            lock (_bitmapGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _gpuBitmap?.Dispose();
                _gpuBitmap = null;
                _gpuWidth = 0;
                _gpuHeight = 0;
                _buffer = null;
                _cachedSlice = null;
                _cachedVideoFrame = null;
                _cachedVideoFrameBuffer = null;
            }
        }
    }

    private sealed class RemoteAudioSink : IDisposable
    {
        private readonly RemoteAudioTrack _track;
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly BufferedWaveProvider _buffer;
        private WaveOutEvent _waveOut;
        private CancellationTokenSource? _cts;
        private byte[] _pcmBuffer = [];
        private int _deviceNumber;

        public RemoteAudioTrack Track => _track;
        public string Identity { get; }

        public RemoteAudioSink(RemoteAudioTrack track, string identity, int sampleRate, int channels, int deviceNumber)
        {
            _track = track;
            Identity = identity;
            _sampleRate = sampleRate;
            _channels = channels;
            _deviceNumber = deviceNumber;
            _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, channels))
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(2),
            };
            _waveOut = CreateWaveOut();
        }

        public void SetDevice(int deviceNumber)
        {
            _deviceNumber = deviceNumber;
            try
            {
                _waveOut.Stop();
            }
            catch
            {
                // ignore
            }

            _waveOut.Dispose();
            _waveOut = CreateWaveOut();
            _waveOut.Play();
        }

        private WaveOutEvent CreateWaveOut()
        {
            var wo = new WaveOutEvent
            {
                DesiredLatency = 100,
                DeviceNumber = _deviceNumber >= 0 ? _deviceNumber : 0,
            };
            wo.Init(_buffer);
            return wo;
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _waveOut.Play();
            _ = PumpAsync(_cts.Token);
        }

        private async Task PumpAsync(CancellationToken ct)
        {
            try
            {
                using var stream = AudioStream.FromTrack(_track, (uint)_sampleRate, (uint)_channels);
                await foreach (var evt in stream.WithCancellation(ct))
                {
                    var frame = evt.Frame;
                    if (frame is null)
                    {
                        continue;
                    }

                    // Prefer zero-copy native ReadOnlySpan<short> Data over allocating arrays.
                    var sampleBytes = MemoryMarshal.AsBytes(frame.Data);
                    if (!sampleBytes.IsEmpty)
                    {
                        EnsurePcmBuffer(sampleBytes.Length);
                        sampleBytes.CopyTo(_pcmBuffer);
                        _buffer.AddSamples(_pcmBuffer, 0, sampleBytes.Length);
                        continue;
                    }

                    var bytes = frame.DataBytes;
                    if (bytes is { Length: > 0 })
                    {
                        EnsurePcmBuffer(bytes.Length);
                        bytes.CopyTo(_pcmBuffer, 0);
                        _buffer.AddSamples(_pcmBuffer, 0, bytes.Length);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // expected
            }
            catch
            {
                // ended
            }
        }

        private void EnsurePcmBuffer(int requiredLength)
        {
            if (_pcmBuffer.Length < requiredLength)
            {
                _pcmBuffer = new byte[requiredLength];
            }
        }

        public void Dispose()
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
                // ignore
            }

            try
            {
                _waveOut.Stop();
            }
            catch
            {
                // ignore
            }

            _waveOut.Dispose();
            _cts?.Dispose();
        }
    }
}
