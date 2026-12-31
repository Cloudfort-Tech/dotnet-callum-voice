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
    // The loudspeaker is the mobile default (iOS sets DefaultToSpeaker, the Android engine
    // aims its AudioTrack at the built-in speaker), so the state starts there and the first
    // toggle is a real change instead of a no-op.
    private bool _speakerEnabled = true;
    private int _reconnectAttempts;
    // Counts connections: work that carries an older number belongs to a socket that was
    // already given up on and must not touch the current one.
    private int _connectionId;
    private volatile bool _mayReconnect;             // false after Disconnect() or a refused key
    private CancellationTokenSource? _reconnectWait;
    private Task? _connecting;
    private readonly object _connectionLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1); // ClientWebSocket allows one send at a time
    private string? _prevRoom;       // room to re-join after reconnect
    private bool _prevMicEnabled;    // mic state to restore after reconnect
    private VoiceChannelV2? _v2;     // Opus + UDP data plane (protocol v2)
    private readonly ConcurrentDictionary<string, (float X, float Y, float Z)> _peerPositions = new();

    // ── Peer tracking ───────────────────────────────────────────
    private readonly ConcurrentDictionary<string, PeerState> _peers = new();
    private Timer? _speakingTimer;
    private long _inboundFaults;
    private long _framesReceived;
    private long _lastFrameTicks;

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
    // Reconnecting comes after InRoom in the enum but has no usable connection.
    public bool IsConnected => _state is VoiceClientState.Connected or VoiceClientState.InRoom;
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
        var previous = _v2;
        var channel = new VoiceChannelV2(_config);
        if (previous is not null) channel.Gate.Enabled = previous.Gate.Enabled; // may be set at runtime
        channel.PcmReady += HandlePeerAudio;
        channel.PeerPositionChanged += OnPeerPositionChanged;
        channel.ChannelDegraded += reason => TransportDegraded?.Invoke(reason);
        channel.PeersAnnounced += AnnouncePeers;
        _v2 = channel;
        previous?.Dispose();
    }

    /// <summary>
    /// Register the room members the relay named in its handshake or room-switch answer.
    /// A peer that has not spoken yet is still in the room, and a client that only lists
    /// the streams it can hear tells the user the call never connected.
    /// </summary>
    private void AnnouncePeers(string[] peerIds)
    {
        foreach (var peerId in peerIds)
        {
            if (string.IsNullOrEmpty(peerId) || peerId == _config.PeerId) continue;
            if (_peers.TryAdd(peerId, new PeerState(peerId))) PeerJoined?.Invoke(peerId);
        }
    }

    // ────────────────────────────────────────────────────────────
    // Connection
    // ────────────────────────────────────────────────────────────

    /// <summary>
    /// Connect to the relay. <paramref name="ct"/> limits the connection attempt only; use
    /// <see cref="Disconnect"/> to end an established session.
    /// </summary>
    public Task ConnectAsync(CancellationToken ct = default)
    {
        lock (_connectionLock)
        {
            if (IsConnected) return Task.CompletedTask;
            if (_connecting is { IsCompleted: false }) return _connecting;

            // Called while a reconnect is waiting, this simply runs it now.
            _reconnectWait?.Cancel();
            _reconnectWait = null;
            if (_state != VoiceClientState.Reconnecting) _reconnectAttempts = 0;
            _mayReconnect = true;
            return _connecting = OpenAsync(ct);
        }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        // A retry stays Reconnecting until it succeeds or the attempts run out.
        if (_state != VoiceClientState.Reconnecting) SetState(VoiceClientState.Connecting);

        int id = Interlocked.Increment(ref _connectionId);
        var cts = new CancellationTokenSource();
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
#if NET9_0_OR_GREATER
        // Without this a connection lost to a network change looks open for minutes.
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
#endif
        _cts = cts;
        _ws = ws;

        try
        {
            // Per connection: the room codec and the UDP token belong to one session.
            if (_config.UseProtocolV2) AttachChannel();

            var url = $"{ResolveScheme()}://{_config.Server}/ws"
                      + $"?room=__lobby__"
                      + $"&peer={Uri.EscapeDataString(_config.PeerId)}"
                      + $"&api_key={Uri.EscapeDataString(_config.ApiKey)}"
                      + _v2?.QueryParams;

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
            await ws.ConnectAsync(new Uri(url), attempt.Token);
        }
        catch (Exception ex)
        {
            if (id == Volatile.Read(ref _connectionId))
            {
                if (ct.IsCancellationRequested) _mayReconnect = false;
                if (IsRefusedKey(ex))
                {
                    _mayReconnect = false;
                    AuthFailed?.Invoke("Authentication failed");
                }
                RaiseError(ex);
                HandleDisconnect(id);
            }
            throw;
        }

        if (id != Volatile.Read(ref _connectionId))
            throw new OperationCanceledException("Disconnected while connecting");

        SetState(VoiceClientState.Connected);
        _reconnectAttempts = 0;
        Connected?.Invoke();
        _ = ReceiveLoopAsync(ws, id, cts.Token);

        // Re-join room if we were in one before disconnect
        if (_prevRoom is { } room)
        {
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
    }

    /// <summary>How ClientWebSocket words an upgrade the relay answered with 401 or 403.</summary>
    private static bool IsRefusedKey(Exception ex)
        => ex is WebSocketException && (ex.Message.Contains("'401'") || ex.Message.Contains("'403'"));

    private void StopReconnecting()
    {
        lock (_connectionLock)
        {
            _mayReconnect = false;
            _reconnectWait?.Cancel();
            _reconnectWait = null;
        }
    }

    public void Disconnect()
    {
        StopReconnecting();
        _prevRoom = null;
        _prevMicEnabled = false;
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
        if (!IsConnected)
            throw new InvalidOperationException("Not connected");

        // The join itself moves this peer on the relay, so no separate leave is sent.
        if (_currentRoom is not null) ExitRoom();

        // "In the room" before the join is sent: the relay's refusal can arrive at once.
        _currentRoom = roomId;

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
                .Append(",\"spatial\":").Append(_config.EnableSpatialAudio ? "true" : "false");
        }
        SetState(VoiceClientState.InRoom);
        int connection = Volatile.Read(ref _connectionId);
        await SendTextAsync(join.Append('}').ToString());

        // Announce v2 so the relay pins the room codec and hands back a UDP token
        // even for clients that joined before this feature existed.
        if (_v2 is not null)
        {
            try { await _v2.AnnounceAsync(SendTextAsync); }
            catch (Exception ex) { RaiseError(ex); }
        }

        // Refused, left or disconnected while the messages were on their way.
        if (connection != Volatile.Read(ref _connectionId) || _currentRoom != roomId) return;

        // Start speaking detection timer
        _speakingTimer?.Dispose();
        _speakingTimer = new Timer(CheckSpeaking, null, 0, SpeakingThresholdCheckMs);

        RoomJoined?.Invoke(roomId);
    }

    public async Task LeaveRoomAsync()
    {
        if (_currentRoom is null) return;
        ExitRoom();
        // Otherwise the relay keeps the seat and goes on sending the room's audio.
        await SendTextAsync("{\"type\":\"leave\"}");
    }

    private void ExitRoom()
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

    private async Task ReceiveLoopAsync(ClientWebSocket ws, int id, CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (id == Volatile.Read(ref _connectionId) && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (id == Volatile.Read(ref _connectionId))
                        HandleClose(result.CloseStatus, result.CloseStatusDescription);
                    break;
                }

                // Accumulate fragmented messages
                var type = result.MessageType;
                var data = new MemoryStream();
                data.Write(buffer, 0, result.Count);
                while (!result.EndOfMessage)
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    data.Write(buffer, 0, result.Count);
                }
                if (id != Volatile.Read(ref _connectionId)) break;

                if (type == WebSocketMessageType.Text) HandleControlSafely(Encoding.UTF8.GetString(data.ToArray()));
                else HandleBinarySafely(data.ToArray());
            }
        }
        catch (OperationCanceledException) { /* expected on disconnect */ }
        catch (Exception ex)
        {
            if (id == Volatile.Read(ref _connectionId)) RaiseError(ex);
        }

        HandleDisconnect(id);
    }

    // ────────────────────────────────────────────────────────────
    // Control channel (JSON)
    // ────────────────────────────────────────────────────────────

    /// <summary>
    /// The relay refused a join (room full, room limit of the plan). The client is already
    /// "in" that room locally, so undo it instead of leaving the app in a silent room.
    /// </summary>
    private bool HandleJoinRefused(string json)
    {
        if (!json.Contains("\"error\"")) return false;
        var msg = JsonFlat.Parse(json);
        if (!msg.IsValid || msg.GetString("type") != "error" || msg.GetString("request") != "join") return false;

        string room = msg.GetString("room") ?? string.Empty;
        if (room == _currentRoom) _ = LeaveRoomAsync();
        RaiseError(new InvalidOperationException(
            $"Could not join room '{room}': {msg.GetString("error") ?? "refused"}"));
        return true;
    }

    /// <summary>
    /// Dispatch one control message without letting it end the connection. A malformed
    /// frame, a JSON shape this client does not know, or an exception from a handler has
    /// to cost one message: escaping here stops the loop while the socket stays open, so
    /// the microphone keeps transmitting and inbound audio never returns for the rest of
    /// the call — with nothing logged.
    /// </summary>
    private void HandleControlSafely(string json)
    {
        try { HandleControlMessage(json); }
        catch (Exception ex) { ReportInboundFault(ex); }
    }

    private void HandleBinarySafely(byte[] data)
    {
        try { HandleBinaryMessage(data); }
        catch (Exception ex) { ReportInboundFault(ex); }
    }

    private void ReportInboundFault(Exception ex)
    {
        Interlocked.Increment(ref _inboundFaults);
        RaiseError(ex);
    }

    /// <summary>Control messages the client could not handle without ending the call.</summary>
    public long InboundFaults => Interlocked.Read(ref _inboundFaults);

    /// <summary>
    /// Audio frames delivered to playback since this client was created, on whichever
    /// carrier is running. Counted where the sample stream is handed to the engine, so a
    /// frame that failed to decode or a refused UDP send is not silently included.
    /// </summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>
    /// When the last inbound audio frame arrived, or null if none ever did. A caller
    /// comparing this against a timer interval is what separates a dead receive path
    /// from an idle room — the two look identical from the speaking events.
    /// </summary>
    public DateTime? LastFrameAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastFrameTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    private void HandleControlMessage(string json)
    {
        if (HandleJoinRefused(json)) return;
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
        // Stamped before anything can return: this is the one funnel every inbound
        // path passes through (v1 PCM, v2 over WebSocket, v2 over UDP), so these two
        // counters are what a caller uses to tell "audio stopped arriving" apart from
        // "nobody is talking" — which the speaking events alone cannot do.
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);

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

    /// <summary>
    /// Arriving Opus packets the codec could not read. Non-zero with a live peer means the
    /// frames are reaching this client and failing to decode — a codec or sample-rate
    /// mismatch, not a silent microphone.
    /// </summary>
    public long CorruptFrames => _v2?.CorruptFrames ?? 0;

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

    private Task SendTextAsync(string text)
        => SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text);

    private async Task SendBinaryAsync(byte[] data)
    {
        try
        {
            await SendAsync(data, WebSocketMessageType.Binary);
        }
        catch (Exception ex)
        {
            RaiseError(ex);
        }
    }

    private async Task SendAsync(byte[] data, WebSocketMessageType type)
    {
        var ws = _ws;
        if (ws?.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // A connection that ended while this waited is not an error of the message.
            if (!ReferenceEquals(ws, _ws) || ws.State != WebSocketState.Open) return;
            await ws.SendAsync(new ArraySegment<byte>(data), type, true, CancellationToken.None).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    // ────────────────────────────────────────────────────────────
    // Disconnect / reconnect handling
    // ────────────────────────────────────────────────────────────

    private void HandleClose(WebSocketCloseStatus? status, string? description)
    {
        if (status is WebSocketCloseStatus.PolicyViolation or (WebSocketCloseStatus)4001)
        {
            _mayReconnect = false;
            AuthFailed?.Invoke(description ?? "Authentication failed");
        }
    }

    private void HandleDisconnect(int id)
    {
        lock (_connectionLock)
        {
            if (id != Volatile.Read(ref _connectionId)) return;
            Interlocked.Increment(ref _connectionId); // only one caller handles this loss
        }

        bool wasLive = IsConnected;
        bool wasRetrying = _state == VoiceClientState.Reconnecting;

        // A failed attempt has no room of its own: keep the one to go back to.
        if (_currentRoom is not null)
        {
            _prevRoom = _currentRoom;
            _prevMicEnabled = _micEnabled;
        }

        Cleanup();

        if (wasLive)
        {
            SetState(VoiceClientState.Disconnected);
            Disconnected?.Invoke();
        }

        CancellationToken wait = default;
        bool retry;
        lock (_connectionLock)
        {
            retry = (wasLive || wasRetrying) && _mayReconnect && _config.AutoReconnect
                    && _reconnectAttempts < _config.MaxReconnectAttempts;
            if (retry)
            {
                _reconnectAttempts++;
                _reconnectWait = new CancellationTokenSource();
                wait = _reconnectWait.Token;
            }
        }

        if (!retry)
        {
            _prevRoom = null;
            _prevMicEnabled = false;
            SetState(VoiceClientState.Disconnected);
            return;
        }

        SetState(VoiceClientState.Reconnecting);
        Reconnecting?.Invoke(_reconnectAttempts);
        _ = ReconnectAfterDelayAsync(wait);
    }

    private async Task ReconnectAfterDelayAsync(CancellationToken wait)
    {
        try
        {
            await Task.Delay(_config.ReconnectDelay, wait).ConfigureAwait(false);
            Task attempt;
            lock (_connectionLock)
            {
                if (wait.IsCancellationRequested) return;
                attempt = _connecting = OpenAsync(CancellationToken.None);
            }
            await attempt.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled, or a failure that OpenAsync already reported and rescheduled.
        }
    }

    // ────────────────────────────────────────────────────────────
    // Cleanup
    // ────────────────────────────────────────────────────────────

    private void Cleanup()
    {
        Interlocked.Increment(ref _connectionId); // the socket being closed no longer counts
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

        var ws = _ws;
        var cts = _cts;
        _ws = null;
        _cts = null;
        if (ws is not null) _ = CloseQuietlyAsync(ws, cts);

        _currentRoom = null;
    }

    /// <summary>Say goodbye off the caller's thread; cancelling first would abort the socket instead.</summary>
    private static async Task CloseQuietlyAsync(ClientWebSocket ws, CancellationTokenSource? cts)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var limit = new CancellationTokenSource(1000);
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token).ConfigureAwait(false);
            }
        }
        catch { /* best effort */ }
        try { cts?.Cancel(); } catch { /* already disposed */ }
        ws.Dispose();
        cts?.Dispose();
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
        return DefaultsToTls(_config.Server) ? "wss" : "ws";
    }

    /// <summary>
    /// TLS unless the relay is local or a bare IP address, which cannot have a public
    /// certificate. The API key travels in the URL, so a named host must not default
    /// to plain text.
    /// </summary>
    internal static bool DefaultsToTls(string server)
    {
        string host = (server ?? string.Empty).Trim().ToLowerInvariant();
        int slash = host.IndexOf('/');
        if (slash >= 0) host = host.Substring(0, slash);
        if (host.StartsWith("[", StringComparison.Ordinal)) return false; // IPv6 literal
        int colon = host.IndexOf(':');
        if (colon >= 0) host = host.Substring(0, colon);
        return !(host.Length == 0 || host == "localhost" || host.EndsWith(".local", StringComparison.Ordinal)
            || System.Net.IPAddress.TryParse(host, out _));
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
        StopReconnecting();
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
