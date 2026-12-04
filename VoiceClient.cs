using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Callum.Voice.Wire;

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
    private VoiceChannelV2? _v2;     // Opus + UDP data plane (protocol v2)
    private readonly ConcurrentDictionary<string, (float X, float Y, float Z)> _peerPositions = new();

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
    /// <summary>The v2 upgrade or the UDP data plane did not come up; audio continues over WebSocket.</summary>
    public event Action<string>? TransportDegraded;
    /// <summary>A remote peer reported a new position in the spatial field.</summary>
    public event Action<string, float, float, float>? PeerMoved;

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

        if (_config.UseProtocolV2) AttachChannel();
    }

    /// <summary>
    /// Create the v2 data plane. Recreated on every connect because the room
    /// codec is negotiated per session.
    /// </summary>
    private void AttachChannel()
    {
        _v2?.Dispose();
        var channel = new VoiceChannelV2(_config);
        channel.PcmReady += HandlePeerAudio;
        channel.PeerPositionChanged += OnPeerPositionChanged;
        channel.ChannelDegraded += reason => TransportDegraded?.Invoke(reason);
        _v2 = channel;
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
                      + $"&api_key={Uri.EscapeDataString(_config.ApiKey)}"
                      + _v2?.QueryParams;

            _ws = new ClientWebSocket();
            await _ws.ConnectAsync(new Uri(url), _cts.Token);

            SetState(VoiceClientState.Connected);
            _reconnectAttempts = 0;
            if (_config.UseProtocolV2 && _v2 is null) AttachChannel();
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
        _v2?.Dispose();
        _v2 = null;
        _peerPositions.Clear();
        SetState(VoiceClientState.Disconnected);
        Disconnected?.Invoke();
    }

    // ────────────────────────────────────────────────────────────
    // Room management
    // ────────────────────────────────────────────────────────────

    public Task JoinRoomAsync(string roomId) => JoinRoomAsync(roomId, CancellationToken.None);

    public async Task JoinRoomAsync(string roomId, CancellationToken ct)
    {
        if (_state < VoiceClientState.Connected)
            throw new InvalidOperationException("Not connected");

        if (_currentRoom is not null)
            await LeaveRoomAsync();

        // Start playback engine so we can receive audio
        _audio.StartPlayback();

        _v2?.SetRoom(roomId);
        _v2?.ClearPeers();
        _peerPositions.Clear();

        // Tell the server we are joining
        var join = new StringBuilder("{\"type\":\"join\",\"room\":")
            .Append(JsonFlat.Quote(roomId))
            .Append(",\"peer\":").Append(JsonFlat.Quote(_config.PeerId))
            .Append(",\"sampleRate\":").Append(_audio.SampleRate);
        if (_v2 is not null)
        {
            join.Append(",\"proto\":2")
                .Append(",\"codec\":").Append(JsonFlat.Quote(_config.UseOpus ? "opus" : "pcm16"))
                .Append(",\"frame_ms\":").Append(_config.OpusFrameMilliseconds)
                .Append(",\"spatial\":").Append(_config.EnableSpatialAudio ? 1 : 0);
        }
        await SendTextAsync(join.Append('}').ToString());

        _currentRoom = roomId;
        SetState(VoiceClientState.InRoom);

        // Announce v2 so the relay pins the room codec and hands back a UDP token
        // even for clients that joined before this feature existed.
        if (_v2 is not null)
        {
            try { await _v2.AnnounceAsync(SendTextAsync); }
            catch (Exception ex) { RaiseError(ex); }
        }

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
            _peerPositions.TryRemove(peerId, out _);
            PeerLeft?.Invoke(peerId);
        }

        _v2?.ClearPeers();
        _v2?.SetRoom(string.Empty);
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

    /// <summary>Playback volume for remote audio (0.0–1.0; above 1.0 boosts where the engine allows).</summary>
    public void SetPlaybackVolume(float volume) => _audio.SetPlaybackVolume(volume);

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

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = new StringBuilder();
                    text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    while (!result.EndOfMessage)
                    {
                        result = await _ws.ReceiveAsync(buffer, ct);
                        text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    }
                    HandleControlMessage(text.ToString());
                    continue;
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
    // Control channel (JSON)
    // ────────────────────────────────────────────────────────────

    private void HandleControlMessage(string json)
    {
        if (_v2 is not null && _v2.OnControlText(json)) return;

        // Legacy control messages the lobby server has always sent.
        var msg = JsonFlat.Parse(json);
        if (!msg.IsValid) return;
        string? type = msg.GetString("type");

        switch (type)
        {
            case "peer_left":
            case "leave":
                var gone = msg.GetString("peer");
                if (gone is not null && _peers.TryRemove(gone, out _))
                {
                    _peerPositions.TryRemove(gone, out _);
                    _v2?.ForgetPeer(gone);
                    _audio.RemovePeer(gone);
                    PeerLeft?.Invoke(gone);
                }
                break;
        }
    }

    // ────────────────────────────────────────────────────────────
    // Packet parsing  – matches Go server format
    // v2: [1B magic=0xCF][1B ver][1B type][1B roomLen][room][1B peerLen][peer][payload]
    // v1: [1B RoomLen][RoomID][1B PeerLen][PeerID][AudioData]
    // ────────────────────────────────────────────────────────────

    private void HandleBinaryMessage(byte[] data)
    {
        if (_v2 is not null && _v2.TryHandleBinary(data)) return;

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

        samples = ApplySpatialMix(peerId, samples);

        _audio.EnqueuePeerAudio(peerId, samples);
        _peers[peerId].Enqueue(samples);
    }

    /// <summary>
    /// Pan and attenuate a peer's stream against the local listener position. The
    /// engine receives mono, so distance and azimuth are applied to the samples
    /// themselves — a peer behind you arrives quieter, not merely quieter in the mix.
    /// </summary>
    private short[] ApplySpatialMix(string peerId, short[] samples)
    {
        if (!_config.EnableSpatialAudio || _v2 is null) return samples;
        if (!_peerPositions.TryGetValue(peerId, out var pos)) return samples;

        var gains = _v2.GainsFor(pos.X, pos.Y, pos.Z);
        if (gains.Left >= 0.999f && gains.Right >= 0.999f) return samples;

        // 0.5 = dead centre of the stereo field the engine renders.
        float factor = (gains.Left + gains.Right) * 0.5f;
        if (factor <= 0.001f) return new short[samples.Length];

        var mixed = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            int v = (int)(samples[i] * factor);
            mixed[i] = (short)(v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v);
        }
        return mixed;
    }

    private void OnPeerPositionChanged(string peerId, float x, float y, float z)
    {
        _peerPositions[peerId] = (x, y, z);
        PeerMoved?.Invoke(peerId, x, y, z);
    }

    /// <summary>
    /// Place the local listener in the room. Remote peers mix their audio against
    /// this position, so moving away from a speaker makes them quieter.
    /// </summary>
    public Task SetLocalPositionAsync(float x, float y, float z, float gain = 1f)
    {
        if (_v2 is null) return Task.CompletedTask;
        return _v2.PublishPositionAsync(x, y, z, gain, SendBinaryAsync);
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
    // Audio capture → data plane
    // ────────────────────────────────────────────────────────────

    private void OnAudioCaptured(short[] samples)
    {
        if (!_micEnabled) return;

        // v2: Opus + noise gate, UDP when bound, otherwise the same framing on
        // the control socket. This is the path that carries ~3 kbps instead of
        // 768 kbps of raw PCM.
        if (_v2 is not null && _v2.Active)
        {
            if (_ws?.State != WebSocketState.Open && !_v2.HasUdp) return;
            _ = _v2.TrySendCaptured(samples, SendBinaryAsync);
            return;
        }

        if (_ws?.State != WebSocketState.Open) return;

        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        _ = SendBinaryAsync(bytes);
    }

    // ────────────────────────────────────────────────────────────
    // v2 surface: transport, latency, codec
    // ────────────────────────────────────────────────────────────

    /// <summary>"udp" when the authenticated data plane is up, otherwise "websocket".</summary>
    public string Transport => _v2?.TransportName ?? "websocket";

    /// <summary>"opus" once the room codec is negotiated, otherwise "pcm16".</summary>
    public string AudioCodec => _v2?.CodecName ?? "pcm16";

    /// <summary>Measured round-trip time to the relay, or <see cref="TimeSpan.Zero"/> before the first sample.</summary>
    public TimeSpan Latency => _v2?.Latency ?? TimeSpan.Zero;

    /// <summary>True when audio is travelling over UDP rather than the WebSocket control channel.</summary>
    public bool IsUsingUdp => _v2?.HasUdp == true;

    /// <summary>
    /// Audio frames the client refused to put on the WebSocket control connection because
    /// <see cref="VoiceConfig.TransportMode"/> required UDP and none was up. Non-zero on a
    /// UDP-only session means "the transport, not the microphone" — see
    /// <see cref="TransportDegraded"/> for the reason.
    /// </summary>
    public long FramesRefused => _v2?.FramesRefused ?? 0;

    /// <summary>Current microphone gate level (RMS, 0–1).</summary>
    public double MicrophoneLevel => _v2?.Gate.LastLevel ?? 0;

    /// <summary>Audio frames the sequence numbers say never arrived, across all peers.</summary>
    public long PacketsLost => _v2?.PacketsLost ?? 0;

    /// <summary>Gap frames the decoder filled, from in-band FEC where the sender carried it.</summary>
    public long FramesConcealed => _v2?.FramesConcealed ?? 0;

    /// <summary>Force the noise gate open or closed at runtime (default follows <see cref="VoiceConfig.EnableNoiseGate"/>).</summary>
    public void SetNoiseGateEnabled(bool enabled)
    {
        if (_v2 is not null) _v2.Gate.Enabled = enabled;
    }

    /// <summary>Ask the relay for a fresh UDP token / re-measure the round trip.</summary>
    public Task RefreshTransportAsync()
    {
        if (_v2 is null) return Task.CompletedTask;
        return _v2.MeasureLatencyAsync(SendTextAsync);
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
        _v2?.Dispose();
        _v2 = null;
        _peerPositions.Clear();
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
