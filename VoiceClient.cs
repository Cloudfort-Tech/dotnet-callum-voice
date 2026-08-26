using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Callum.Voice;

/// <summary>
/// Cross-platform voice-chat client.
/// Connects to the Go voice service over WebSocket, captures microphone audio
/// via a platform-specific <see cref="IAudioEngine"/>, and plays back remote peer audio.
/// </summary>
public sealed class VoiceClient : IDisposable
{
    // ── Constants ───────────────────────────────────────────────
    private const int SpeakingThresholdCheckMs = 80;
    private const double SpeakingRmsThreshold = 0.012;
    private const int PeerRingCapacity = 96_000; // ~2 s at 48 kHz

    // ── Config & state ──────────────────────────────────────────
    private readonly VoiceConfig _config;
    private readonly IAudioEngine _audio;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private VoiceClientState _state = VoiceClientState.Disconnected;
    private string? _currentRoom;
    private bool _micEnabled;
    private bool _speakerEnabled;
    private int _reconnectAttempts;
    private string? _prevRoom;       // room to re-join after reconnect
    private bool _prevMicEnabled;    // mic state to restore after reconnect

    // ── Peer tracking ───────────────────────────────────────────
    private readonly ConcurrentDictionary<string, PeerState> _peers = new();
    private Timer? _speakingTimer;

    // ── Events ──────────────────────────────────────────────────
    public event Action? Connected;
    public event Action? Disconnected;
    public event Action<int>? Reconnecting;
    public event Action<string>? AuthFailed;
    public event Action<string>? RoomJoined;
    public event Action<string>? RoomLeft;
    public event Action<string>? PeerJoined;
    public event Action<string>? PeerLeft;
    public event Action<string>? PeerSpeaking;
    public event Action<string>? PeerStopped;
    public event Action? MicEnabled;
    public event Action? MicDisabled;
    public event Action? SpeakerEnabled;
    public event Action? SpeakerDisabled;
    public event Action<Exception>? Error;
    public event Action<VoiceClientState>? StateChanged;

    // ── Properties ──────────────────────────────────────────────
    public VoiceClientState State => _state;
    public bool IsConnected => _state >= VoiceClientState.Connected;
    public bool IsInRoom => _state == VoiceClientState.InRoom;
    public bool IsMicEnabled => _micEnabled;
    public bool IsSpeakerEnabled => _speakerEnabled;
    public string? CurrentRoom => _currentRoom;
    public IReadOnlyCollection<string> Peers => _peers.Keys.ToList().AsReadOnly();

    // ────────────────────────────────────────────────────────────
    // Constructor
    // ────────────────────────────────────────────────────────────

    public VoiceClient(VoiceConfig config, IAudioEngine audioEngine)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _audio = audioEngine ?? throw new ArgumentNullException(nameof(audioEngine));
        _audio.AudioCaptured += OnAudioCaptured;
        _audio.ErrorOccurred += msg => RaiseError(new Exception(msg));
    }

    // ────────────────────────────────────────────────────────────
    // Connection
    // ────────────────────────────────────────────────────────────

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_state >= VoiceClientState.Connected) return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        SetState(VoiceClientState.Connecting);

        try
        {
            var scheme = ResolveScheme();
            var url = $"{scheme}://{_config.Server}/ws"
                      + $"?room=__lobby__"
                      + $"&peer={Uri.EscapeDataString(_config.PeerId)}"
                      + $"&api_key={Uri.EscapeDataString(_config.ApiKey)}";

            _ws = new ClientWebSocket();
            await _ws.ConnectAsync(new Uri(url), _cts.Token);

            SetState(VoiceClientState.Connected);
            _reconnectAttempts = 0;
            Connected?.Invoke();

            // Re-join room if we were in one before disconnect
            if (_prevRoom is not null)
            {
                var room = _prevRoom;
                var restoreMic = _prevMicEnabled;
                _prevRoom = null;
                _prevMicEnabled = false;
                try
                {
                    await JoinRoomAsync(room);
                    if (restoreMic)
                        await EnableMicAsync();
                }
                catch (Exception ex)
                {
                    RaiseError(ex);
                }
            }

            _ = ReceiveLoopAsync(_cts.Token);
        }
        catch (Exception ex)
        {
            SetState(VoiceClientState.Disconnected);
            RaiseError(ex);
            throw;
        }
    }

    public void Disconnect()
    {
        _config.AutoReconnect = false; // prevent auto-reconnect
        Cleanup();
        SetState(VoiceClientState.Disconnected);
        Disconnected?.Invoke();
    }

    // ────────────────────────────────────────────────────────────
    // Room management
    // ────────────────────────────────────────────────────────────

    public async Task JoinRoomAsync(string roomId)
    {
        if (_state < VoiceClientState.Connected)
            throw new InvalidOperationException("Not connected");

        if (_currentRoom is not null)
            await LeaveRoomAsync();

        // Start playback engine so we can receive audio
        _audio.StartPlayback();

        // Tell the server we are joining
        var joinObj = new JsonObject
        {
            ["type"] = "join",
            ["room"] = roomId,
            ["peer"] = _config.PeerId,
            ["sampleRate"] = _audio.SampleRate,
        };
        await SendTextAsync(joinObj.ToJsonString());

        _currentRoom = roomId;
        SetState(VoiceClientState.InRoom);

        // Start speaking detection timer
        _speakingTimer = new Timer(CheckSpeaking, null, 0, SpeakingThresholdCheckMs);

        RoomJoined?.Invoke(roomId);
    }

    public async Task LeaveRoomAsync()
    {
        if (_currentRoom is null) return;

        StopMic();
        _speakingTimer?.Dispose();
        _speakingTimer = null;

        var room = _currentRoom;

        // Notify peers leaving
        foreach (var peerId in _peers.Keys)
        {
            _peers.TryRemove(peerId, out _);
            PeerLeft?.Invoke(peerId);
        }

        _audio.ClearPeers();
        _audio.StopPlayback();

        _currentRoom = null;
        SetState(VoiceClientState.Connected);
        RoomLeft?.Invoke(room);
    }

    // ────────────────────────────────────────────────────────────
    // Microphone control
    // ────────────────────────────────────────────────────────────

    public async Task EnableMicAsync()
    {
        if (_micEnabled) return;
        if (_state != VoiceClientState.InRoom)
            throw new InvalidOperationException("Must be in a room to enable mic");

        var granted = await _audio.RequestMicrophonePermission();
        if (!granted)
            throw new UnauthorizedAccessException("Microphone permission denied");

        _audio.StartCapture();
        _micEnabled = true;
        MicEnabled?.Invoke();
    }

    public void DisableMic()
    {
        if (!_micEnabled) return;
        _audio.StopCapture();
        _micEnabled = false;
        MicDisabled?.Invoke();
    }

    public async Task<bool> ToggleMicAsync()
    {
        if (_micEnabled) { DisableMic(); return false; }
        await EnableMicAsync();
        return true;
    }

    // ────────────────────────────────────────────────────────────
    // Speaker control
    // ────────────────────────────────────────────────────────────

    public void EnableSpeaker()
    {
        if (_speakerEnabled) return;
        _speakerEnabled = true;
        _audio.SetSpeakerphoneOn(true);
        SpeakerEnabled?.Invoke();
    }

    public void DisableSpeaker()
    {
        if (!_speakerEnabled) return;
        _speakerEnabled = false;
        _audio.SetSpeakerphoneOn(false);
        SpeakerDisabled?.Invoke();
    }

    public bool ToggleSpeaker()
    {
        if (_speakerEnabled) { DisableSpeaker(); return false; }
        EnableSpeaker();
        return true;
    }

    // ────────────────────────────────────────────────────────────
    // WebSocket receive loop
    // ────────────────────────────────────────────────────────────

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested && _ws?.State == WebSocketState.Open)
            {
                var result = await _ws.ReceiveAsync(buffer, ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    HandleClose(result.CloseStatus, result.CloseStatusDescription);
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    // Accumulate fragmented frames
                    var data = new MemoryStream();
                    data.Write(buffer, 0, result.Count);
                    while (!result.EndOfMessage)
                    {
                        result = await _ws.ReceiveAsync(buffer, ct);
                        data.Write(buffer, 0, result.Count);
                    }
                    HandleBinaryMessage(data.ToArray());
                }
            }
        }
        catch (OperationCanceledException) { /* expected on disconnect */ }
        catch (WebSocketException ex)
        {
            RaiseError(ex);
        }

        HandleDisconnect();
    }

    // ────────────────────────────────────────────────────────────
    // Packet parsing  – matches Go server format
    // [1B RoomLen][RoomID][1B PeerLen][PeerID][AudioData]
    // ────────────────────────────────────────────────────────────

    private void HandleBinaryMessage(byte[] data)
    {
        if (data.Length < 4) return;

        int roomLen = data[0];
        if (data.Length < 2 + roomLen) return;

        int peerLen = data[1 + roomLen];
        if (data.Length < 2 + roomLen + peerLen) return;

        string peerId = Encoding.UTF8.GetString(data, 2 + roomLen, peerLen);
        if (peerId == _config.PeerId) return; // ignore own echo

        int audioOffset = 2 + roomLen + peerLen;
        int audioLen = data.Length - audioOffset;
        if (audioLen == 0) return;

        // Convert PCM bytes → short[]
        int sampleCount = audioLen / 2;
        var samples = new short[sampleCount];
        Buffer.BlockCopy(data, audioOffset, samples, 0, sampleCount * 2);

        HandlePeerAudio(peerId, samples);
    }

    private void HandlePeerAudio(string peerId, short[] samples)
    {
        if (!_peers.ContainsKey(peerId))
        {
            _peers[peerId] = new PeerState(peerId);
            PeerJoined?.Invoke(peerId);
        }

        _audio.EnqueuePeerAudio(peerId, samples);
        _peers[peerId].Enqueue(samples);
    }

    // ────────────────────────────────────────────────────────────
    // Speaking detection
    // ────────────────────────────────────────────────────────────

    private void CheckSpeaking(object? state)
    {
        foreach (var (peerId, peer) in _peers)
        {
            double rms = peer.ComputeRms();
            bool wasSpeaking = peer.IsSpeaking;
            bool isSpeaking = rms > SpeakingRmsThreshold;

            if (isSpeaking != wasSpeaking)
            {
                peer.IsSpeaking = isSpeaking;
                if (isSpeaking) PeerSpeaking?.Invoke(peerId);
                else PeerStopped?.Invoke(peerId);
            }

            peer.RmsLevel = rms;
        }
    }

    public bool IsPeerSpeaking(string peerId)
        => _peers.TryGetValue(peerId, out var p) && p.IsSpeaking;

    public bool IsPeerSpeaking(string peerId, out double level)
    {
        if (_peers.TryGetValue(peerId, out var p))
        {
            level = p.RmsLevel;
            return p.IsSpeaking;
        }
        level = 0;
        return false;
    }

    // ────────────────────────────────────────────────────────────
    // Audio capture → WebSocket
    // ────────────────────────────────────────────────────────────

    private void OnAudioCaptured(short[] samples)
    {
        if (!_micEnabled || _ws?.State != WebSocketState.Open) return;

        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        _ = SendBinaryAsync(bytes);
    }

    // ────────────────────────────────────────────────────────────
    // Send helpers
    // ────────────────────────────────────────────────────────────

    private async Task SendTextAsync(string text)
    {
        if (_ws?.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts?.Token ?? CancellationToken.None);
    }

    private async Task SendBinaryAsync(byte[] data)
    {
        if (_ws?.State != WebSocketState.Open) return;
        try
        {
            await _ws.SendAsync(data, WebSocketMessageType.Binary, true, _cts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            RaiseError(ex);
        }
    }

    // ────────────────────────────────────────────────────────────
    // Disconnect / reconnect handling
    // ────────────────────────────────────────────────────────────

    private void HandleClose(WebSocketCloseStatus? status, string? description)
    {
        if (status is WebSocketCloseStatus.PolicyViolation or (WebSocketCloseStatus)4001)
        {
            AuthFailed?.Invoke(description ?? "Authentication failed");
            _config.AutoReconnect = false;
        }
    }

    private void HandleDisconnect()
    {
        var wasConnected = _state >= VoiceClientState.Connected;

        // Save state before cleanup so we can restore after reconnect
        _prevRoom = _currentRoom;
        _prevMicEnabled = _micEnabled;

        Cleanup();

        if (!wasConnected) return;

        SetState(VoiceClientState.Disconnected);
        Disconnected?.Invoke();

        if (_config.AutoReconnect && _reconnectAttempts < _config.MaxReconnectAttempts)
        {
            _reconnectAttempts++;
            SetState(VoiceClientState.Reconnecting);
            Reconnecting?.Invoke(_reconnectAttempts);
            _ = Task.Delay(_config.ReconnectDelay).ContinueWith(_ =>
            {
                ConnectAsync().ContinueWith(t =>
                {
                    if (t.IsFaulted) RaiseError(t.Exception?.InnerException ?? t.Exception!);
                });
            });
        }
    }

    // ────────────────────────────────────────────────────────────
    // Cleanup
    // ────────────────────────────────────────────────────────────

    private void Cleanup()
    {
        StopMic();
        _speakingTimer?.Dispose();
        _speakingTimer = null;

        _audio.ClearPeers();
        _audio.StopPlayback();

        foreach (var peerId in _peers.Keys)
        {
            _peers.TryRemove(peerId, out _);
            PeerLeft?.Invoke(peerId);
        }

        try { _ws?.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(1000); } catch { }
        _ws?.Dispose();
        _ws = null;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        _currentRoom = null;
    }

    private void StopMic()
    {
        if (!_micEnabled) return;
        _audio.StopCapture();
        _micEnabled = false;
    }

    // ────────────────────────────────────────────────────────────
    // Helpers
    // ────────────────────────────────────────────────────────────

    private string ResolveScheme()
    {
        if (_config.UseTls == true) return "wss";
        if (_config.UseTls == false) return "ws";
        return "ws";
    }

    private void SetState(VoiceClientState newState)
    {
        if (_state == newState) return;
        _state = newState;
        StateChanged?.Invoke(newState);
    }

    private void RaiseError(Exception ex) => Error?.Invoke(ex);

    public void Dispose()
    {
        _config.AutoReconnect = false;
        Cleanup();
        _audio.AudioCaptured -= OnAudioCaptured;
    }

    // ────────────────────────────────────────────────────────────
    // Peer state (ring buffer + speaking detection)
    // ────────────────────────────────────────────────────────────

    private sealed class PeerState
    {
        private readonly short[] _ring = new short[PeerRingCapacity];
        private int _write;
        private int _length;
        private readonly object _lock = new();

        public string PeerId { get; }
        public bool IsSpeaking { get; set; }
        public double RmsLevel { get; set; }

        public PeerState(string peerId) => PeerId = peerId;

        public void Enqueue(short[] samples)
        {
            lock (_lock)
            {
                // Drop oldest if overflow
                if (_length + samples.Length > PeerRingCapacity)
                {
                    int drop = _length + samples.Length - PeerRingCapacity;
                    _length -= drop;
                }
                for (int i = 0; i < samples.Length; i++)
                {
                    _ring[(_write + i) % PeerRingCapacity] = samples[i];
                }
                _write = (_write + samples.Length) % PeerRingCapacity;
                _length += samples.Length;
            }
        }

        public double ComputeRms()
        {
            lock (_lock)
            {
                int count = Math.Min(_length, 480); // ~10 ms at 48 kHz
                if (count == 0) return 0;

                double sum = 0;
                int start = (_write - count + PeerRingCapacity) % PeerRingCapacity;
                for (int i = 0; i < count; i++)
                {
                    double v = _ring[(start + i) % PeerRingCapacity] / 32768.0;
                    sum += v * v;
                }
                return Math.Sqrt(sum / count);
            }
        }

        public void Clear()
        {
            lock (_lock) { _write = 0; _length = 0; IsSpeaking = false; RmsLevel = 0; }
        }
    }
}
