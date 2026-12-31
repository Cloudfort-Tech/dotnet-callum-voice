namespace Callum.Voice;

/// <summary>
/// Configuration for connecting to the voice chat service.
/// </summary>
public sealed class VoiceConfig
{
    /// <summary>Server address (e.g. "callem.cloudfort.ir"). Do NOT include scheme or port.</summary>
    public string Server { get; set; } = string.Empty;

    /// <summary>API key obtained from account registration (vc_live_...).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Unique identifier for this peer / user.</summary>
    public string PeerId { get; set; } = string.Empty;

    /// <summary>Use WSS (TLS) instead of WS. <c>null</c> means WSS, except for localhost, *.local and bare IP addresses.</summary>
    public bool? UseTls { get; set; }

    /// <summary>Audio sample rate in Hz (default 48 000).</summary>
    public int SampleRate { get; set; } = 48_000;

    /// <summary>Automatically reconnect on unexpected disconnect (default <c>true</c>).</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>Maximum reconnection attempts before giving up (default 5).</summary>
    public int MaxReconnectAttempts { get; set; } = 5;

    /// <summary>Delay between reconnection attempts (default 2 s).</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Enable platform echo cancellation (default <c>true</c>).</summary>
    public bool EchoCancellation { get; set; } = true;

    /// <summary>Enable platform noise suppression (default <c>true</c>).</summary>
    public bool NoiseSuppression { get; set; } = true;

    /// <summary>Enable platform automatic gain control (default <c>true</c>).</summary>
    public bool AutoGainControl { get; set; } = true;

    // ── Protocol v2: Opus, UDP data plane, spatial audio ───────────

    /// <summary>
    /// Negotiate protocol v2 (Opus + authenticated UDP). Set <c>false</c> to keep
    /// the legacy PCM-over-WebSocket framing when talking to an old server.
    /// </summary>
    public bool UseProtocolV2 { get; set; } = true;

    /// <summary>Encode with Opus instead of streaming raw Int16 PCM (default <c>true</c>).</summary>
    public bool UseOpus { get; set; } = true;

    /// <summary>Opus frame size in milliseconds. Opus accepts 2.5, 5, 10, 20, 40 or 60.</summary>
    public int OpusFrameMilliseconds { get; set; } = 20;

    /// <summary>Opus target bitrate in bits/s (default 24 000 — wideband voice at ~3 kbps of the wire).</summary>
    public int OpusBitrate { get; set; } = 24_000;

    /// <summary>Encoder complexity 0–10 (default 10; higher costs CPU, not latency).</summary>
    public int OpusComplexity { get; set; } = 10;

    /// <summary>Opus discontinuous transmission: silence compresses to near nothing.</summary>
    public bool EnableOpusDtx { get; set; } = true;

    /// <summary>
    /// Ask the encoder to embed redundant data in every packet (in-band FEC) so a
    /// single lost datagram is recoverable at the receiver.
    /// </summary>
    public bool EnableOpusFec { get; set; } = true;

    /// <summary>Packet loss assumed by the encoder, in percent. Drives FEC redundancy.</summary>
    public int ExpectedPacketLossPercent { get; set; } = 15;

    /// <summary>
    /// Suppress the microphone before it reaches the encoder when the room is
    /// quiet. This is the cheap, deterministic half of noise control; platform
    /// noise suppression (<see cref="NoiseSuppression"/>) stays enabled alongside it.
    /// </summary>
    public bool EnableNoiseGate { get; set; } = true;

    /// <summary>RMS level (0–1) at which the gate opens. 0 keeps the adaptive floor.</summary>
    public float NoiseGateThreshold { get; set; } = 0.012f;

    /// <summary>How long the gate stays open after speech stops (default 220 ms).</summary>
    public TimeSpan NoiseGateHangover { get; set; } = TimeSpan.FromMilliseconds(220);

    /// <summary>Send and honour per-peer positions so audio is panned by distance (default <c>true</c>).</summary>
    public bool EnableSpatialAudio { get; set; } = true;

    /// <summary>Distances beyond this are fully attenuated (metres, default 60).</summary>
    public float SpatialMaxDistance { get; set; } = 60f;

    /// <summary>Within this distance a peer is heard at full level (metres, default 1).</summary>
    public float SpatialMinDistance { get; set; } = 1f;

    /// <summary>Seconds to wait for the UDP handshake before staying on WebSocket (default 5).</summary>
    public int UdpHandshakeTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// Which carrier the audio data plane uses: <c>Auto</c> binds UDP when the relay
    /// offers a token and falls back to WebSocket silently, <c>WebSocket</c> never opens
    /// a UDP socket even when a token is issued, <c>Udp</c> requires the UDP plane and
    /// refuses to carry audio over the control connection (default <c>Auto</c>).
    /// Flipping it changes the socket, never the v2 framing on the wire.
    /// </summary>
    public TransportMode TransportMode { get; set; } = TransportMode.Auto;

    /// <summary>
    /// Pin the UDP endpoint instead of using the host the relay advertises. Needed by
    /// the real deployment shape where the control plane is served behind a domain /
    /// reverse proxy while UDP only answers on the raw public IP (e.g.
    /// "194.62.43.188"). Empty = use the advertised host. Applies whenever a bind is
    /// allowed (<c>Auto</c> and <c>Udp</c>).
    /// </summary>
    public string UdpHostOverride { get; set; } = string.Empty;

    /// <summary>UDP port pin; 0 = use the port the relay advertises.</summary>
    public int UdpPortOverride { get; set; } = 0;
}
