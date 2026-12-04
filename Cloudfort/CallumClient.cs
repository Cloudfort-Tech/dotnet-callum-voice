using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cloudfort.Callum
{
    /// <summary>
    /// The documented entry point of the Callum voice SDK:
    ///
    /// <code>
    /// using Cloudfort.Callum;
    ///
    /// var client = new CallumClient("vc_live_YOUR_API_KEY");
    /// await client.JoinRoomAsync("meeting-room", cancellationToken);
    /// </code>
    ///
    /// UDP or WebSocket/TCP for the audio itself is one switch —
    /// <c>TransportMode</c> on the constructor, on <see cref="SetTransportMode"/> or
    /// directly on <c>Config</c>:
    ///
    /// <code>
    /// var client = new CallumClient("vc_live_YOUR_API_KEY", transportMode: TransportMode.Udp);
    /// // UDP only answers on the raw public IP behind a proxied control plane: pin it.
    /// client.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);
    /// </code>
    ///
    /// On a platform target (net10.0-android / -ios / -maccatalyst / -windows) that
    /// snippet is the whole setup: the constructor picks the built-in
    /// <see cref="global::Callum.Voice.IAudioEngine"/> for the running OS.
    ///
    /// Audio capture and playback are platform-specific, so the netstandard2.1 asset
    /// — the one Unity resolves — carries no native engine. Register one before the
    /// first connect there:
    ///
    /// <code>
    /// // Unity (the Unity package does this itself in its own CallumClient)
    /// CallumClient.UseAudioEngine(() =&gt; new CallumUnity.UnityAudioEngine());
    /// // or hand any engine to the constructor, which is also the DI route
    /// var client = new CallumClient("vc_live_YOUR_API_KEY", serviceProvider.GetRequiredService&lt;IAudioEngine&gt;());
    /// </code>
    /// </summary>
    public sealed class CallumClient : IDisposable
    {
        /// <summary>Relay host the docs advertise.</summary>
        public const string DefaultServer = "callem.cloudfort.ir";

        static Func<global::Callum.Voice.IAudioEngine>? _engineFactory;

        readonly global::Callum.Voice.VoiceClient _client;
        readonly global::Callum.Voice.VoiceConfig _config;
        readonly string _apiKey;
        readonly List<IDisposable> _subscriptions = new();

        /// <summary>Install the platform audio engine factory. Overrides the built-in engine.</summary>
        public static void UseAudioEngine(Func<global::Callum.Voice.IAudioEngine> factory)
            => _engineFactory = factory ?? throw new ArgumentNullException(nameof(factory));

        /// <summary>
        /// The engine compiled into this target: the native one on a platform TFM,
        /// <c>null</c> on netstandard2.1 (Unity), which ships its own.
        /// </summary>
        static global::Callum.Voice.IAudioEngine? CreatePlatformEngine()
        {
#if ANDROID || IOS || MACCATALYST || WINDOWS
            return new global::Callum.Voice.AudioEngine();
#else
            return null;
#endif
        }

        /// <summary>
        /// Create a client for an API key using the audio engine built for this target.
        /// </summary>
        /// <param name="apiKey">Account API key (<c>vc_live_...</c>).</param>
        /// <param name="server">Relay host without scheme; defaults to <see cref="DefaultServer"/>.</param>
        /// <param name="peerId">Peer id; a stable one is required for reconnection. Random when omitted.</param>
        /// <param name="config">Full configuration to use instead of building one from the arguments.</param>
        /// <param name="transportMode">
        /// The UDP/TCP switch: <c>Auto</c> (default) binds UDP when the relay offers a token
        /// and falls back silently, <c>WebSocket</c> never opens a UDP socket, <c>Udp</c>
        /// requires one and carries no audio over the control connection. An explicit value
        /// here overrides a <paramref name="config"/> that says otherwise; <c>Auto</c> leaves
        /// the config's own choice in place.
        /// </param>
        public CallumClient(string apiKey, string? server = null, string? peerId = null,
                            global::Callum.Voice.VoiceConfig? config = null,
                            global::Callum.Voice.TransportMode transportMode = global::Callum.Voice.TransportMode.Auto)
            : this(apiKey, null!, server, peerId, config, transportMode)
        {
        }

        /// <summary>
        /// Create a client with an engine supplied by the caller — the route for
        /// dependency injection and for hosts whose target carries no native engine.
        /// A <c>null</c> engine (from the other overload) falls back to
        /// <see cref="UseAudioEngine"/> and then to the platform engine.
        /// </summary>
        /// <param name="transportMode">The UDP/TCP switch; see the other constructor.</param>
        public CallumClient(string apiKey, global::Callum.Voice.IAudioEngine audioEngine,
                            string? server = null, string? peerId = null,
                            global::Callum.Voice.VoiceConfig? config = null,
                            global::Callum.Voice.TransportMode transportMode = global::Callum.Voice.TransportMode.Auto)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("Callum API key is required (vc_live_...).", nameof(apiKey));

            _apiKey = apiKey.Trim();
            _config = config ?? new global::Callum.Voice.VoiceConfig
            {
                Server = string.IsNullOrWhiteSpace(server) ? DefaultServer : server!,
                ApiKey = _apiKey,
                PeerId = peerId ?? "peer-" + Guid.NewGuid().ToString("N").Substring(0, 12),
            };

            if (string.IsNullOrEmpty(_config.ApiKey)) _config.ApiKey = _apiKey;

            // One assignment decides the data plane. Auto is the field default, so it only
            // overrides a config that was left in a stricter mode by mistake.
            if (transportMode != global::Callum.Voice.TransportMode.Auto)
                _config.TransportMode = transportMode;

            var engine = (audioEngine ?? _engineFactory?.Invoke() ?? CreatePlatformEngine())
                ?? throw new InvalidOperationException(
                    "No audio engine for this target. The netstandard2.1 asset carries no native capture; call "
                    + "CallumClient.UseAudioEngine(() => new YourPlatformAudioEngine()) or pass the engine to the "
                    + "constructor. A MAUI app on android/ios/maccatalyst/windows does not need either.");

            _client = new global::Callum.Voice.VoiceClient(_config, engine);
        }

        // ── Connection ────────────────────────────────────────────

        /// <summary>Connect to the relay lobby. Idempotent.</summary>
        public Task ConnectAsync(CancellationToken cancellationToken = default)
            => _client.IsConnected ? Task.CompletedTask : _client.ConnectAsync(cancellationToken);

        /// <summary>
        /// Join a room, connecting first if needed. Voice is Opus-encoded and, once
        /// the relay hands back a UDP token, carried over the UDP data plane.
        /// </summary>
        public async Task JoinRoomAsync(string roomId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(roomId))
                throw new ArgumentException("Room id is required.", nameof(roomId));

            if (!_client.IsConnected) await ConnectAsync(cancellationToken).ConfigureAwait(false);
            await _client.JoinRoomAsync(roomId, cancellationToken).ConfigureAwait(false);
        }

        public Task LeaveRoomAsync() => _client.LeaveRoomAsync();
        public void Disconnect() => _client.Disconnect();

        // ── Microphone ────────────────────────────────────────────

        public Task EnableMicAsync() => _client.EnableMicAsync();
        public void DisableMic() => _client.DisableMic();

        /// <summary>Mic on/off in one call; returns the new state.</summary>
        public Task<bool> ToggleMicAsync() => _client.ToggleMicAsync();

        /// <summary>Whether the microphone is currently transmitted.</summary>
        public bool IsMicEnabled => _client.IsMicEnabled;

        /// <summary>Route voice to the loudspeaker instead of the earpiece (mobile).</summary>
        public void SetSpeakerphone(bool on)
        {
            if (on) _client.EnableSpeaker();
            else _client.DisableSpeaker();
        }

        /// <summary>Playback volume, 0.0–1.0.</summary>
        public void SetVolume(float volume) => _client.SetPlaybackVolume(volume);

        // ── Room state (the JS-shaped surface the docs list) ──────

        /// <summary>Peers currently sending audio.</summary>
        public IReadOnlyCollection<string> GetPeers() => _client.Peers;

        /// <summary>Convenience alias of <see cref="GetPeers"/>.</summary>
        public IReadOnlyCollection<string> Peers => _client.Peers;

        /// <summary>The room this client is in, or <c>null</c>.</summary>
        public string? GetCurrentRoom() => _client.CurrentRoom;

        /// <summary>Whether a peer's recent audio is above the speaking threshold.</summary>
        public bool IsPeerSpeaking(string peerId) => _client.IsPeerSpeaking(peerId);

        /// <summary>Same as <see cref="IsPeerSpeaking(string)"/>, plus the peer's level (0–1).</summary>
        public bool IsPeerSpeaking(string peerId, out double level) => _client.IsPeerSpeaking(peerId, out level);

        /// <summary>"udp" or "websocket" — which plane the audio is actually on.</summary>
        public string Transport => _client.Transport;

        /// <summary>
        /// Audio frames refused because UDP was required and no UDP plane was up. The
        /// explanation for a UDP-required room nobody hears you in; see
        /// <see cref="TransportDegraded"/> for the reason it happened.
        /// </summary>
        public long FramesRefused => _client.FramesRefused;

        /// <summary>
        /// Flip the audio data plane between UDP and WebSocket/TCP. This writes the
        /// configuration, so it takes hold on the next join (and on the relay's next token
        /// renewal) and never tears down a live session by itself: the plane already
        /// carrying audio keeps carrying it until the channel is rebuilt.
        /// </summary>
        /// <param name="mode">
        /// <c>Auto</c> — UDP when the relay offers a token, silent WebSocket fallback;
        /// <c>WebSocket</c> — never open a UDP socket; <c>Udp</c> — UDP required, no audio
        /// over the control connection, and a missing plane is reported instead of hidden.
        /// </param>
        /// <param name="udpHostOverride">
        /// Pin the UDP host regardless of what the relay advertises — the shape a proxied
        /// control plane needs, where UDP only answers on the raw public IP. Empty = the
        /// advertised host.
        /// </param>
        /// <param name="udpPortOverride">Pin the UDP port; 0 = the advertised port.</param>
        public void SetTransportMode(global::Callum.Voice.TransportMode mode,
                                     string udpHostOverride = "", int udpPortOverride = 0)
        {
            _config.TransportMode = mode;
            _config.UdpHostOverride = string.IsNullOrEmpty(udpHostOverride) ? string.Empty : udpHostOverride.Trim();
            _config.UdpPortOverride = udpPortOverride > 0 ? udpPortOverride : 0;
        }

        /// <summary>"opus" or "pcm16" — the negotiated room codec.</summary>
        public string AudioCodec => _client.AudioCodec;

        /// <summary>Round trip to the relay, measured from real traffic.</summary>
        public TimeSpan Latency => _client.Latency;

        /// <summary>Round trip in milliseconds (0 until the first sample).</summary>
        public double LatencyMs => _client.Latency.TotalMilliseconds;

        /// <summary>Move the local listener; remote audio is panned against this.</summary>
        public Task SetPositionAsync(float x, float y, float z, float gain = 1f)
            => _client.SetLocalPositionAsync(x, y, z, gain);

        // ── Events ────────────────────────────────────────────────

        public event Action? Connected { add => _client.Connected += value; remove => _client.Connected -= value; }
        public event Action? Disconnected { add => _client.Disconnected += value; remove => _client.Disconnected -= value; }
        public event Action<string>? RoomJoined { add => _client.RoomJoined += value; remove => _client.RoomJoined -= value; }
        public event Action<string>? RoomLeft { add => _client.RoomLeft += value; remove => _client.RoomLeft -= value; }
        public event Action<string>? PeerJoined { add => _client.PeerJoined += value; remove => _client.PeerJoined -= value; }
        public event Action<string>? PeerLeft { add => _client.PeerLeft += value; remove => _client.PeerLeft -= value; }
        public event Action<string>? PeerSpeaking { add => _client.PeerSpeaking += value; remove => _client.PeerSpeaking -= value; }
        public event Action<string>? PeerStopped { add => _client.PeerStopped += value; remove => _client.PeerStopped -= value; }
        public event Action<string, float, float, float>? PeerMoved { add => _client.PeerMoved += value; remove => _client.PeerMoved -= value; }
        public event Action<string>? TransportDegraded { add => _client.TransportDegraded += value; remove => _client.TransportDegraded -= value; }
        public event Action<Exception>? Error { add => _client.Error += value; remove => _client.Error -= value; }

        /// <summary>The underlying client, for the settings the facade does not project.</summary>
        public global::Callum.Voice.VoiceClient Inner => _client;

        /// <summary>Configuration in use (server, codec, gate and spatial settings).</summary>
        public global::Callum.Voice.VoiceConfig Config => _config;

        public void Dispose()
        {
            foreach (var s in _subscriptions) s.Dispose();
            _subscriptions.Clear();
            _client.Dispose();
        }
    }
}
