using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Callum.Voice.Audio;
using Callum.Voice.Codec;
using Callum.Voice.Transport;
using Callum.Voice.Wire;

namespace Callum.Voice
{
    /// <summary>
    /// Protocol v2 data plane: Opus + in-band FEC carried over an authenticated
    /// UDP channel, with the WebSocket control connection as the fallback path.
    /// A single instance is owned by <see cref="VoiceClient"/>.
    ///
    /// This file intentionally depends only on the .NET Standard surface (no
    /// System.Text.Json) so the same sources compile inside Unity.
    /// </summary>
    sealed class VoiceChannelV2 : IDisposable
    {
        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        readonly VoiceConfig _config;
        readonly NoiseGate _gate = new NoiseGate();
        readonly SpatialField _field = new SpatialField();
        readonly ConcurrentDictionary<string, OpusFrameDecoder> _decoders = new();
        readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        OpusEncoderPipeline? _encoder;
        UdpDataChannel? _udp;
        uint _sendSeq;
        string _room = string.Empty;
        string _roomCodec = CallumProtocol.CodecOpus;
        string? _udpToken, _udpHost;
        int _udpPort;
        long _pingSentTicks;
        Func<string, Task>? _sendControl;
        long _lastStatsTicks;
        const long StatsReportIntervalTicks = TimeSpan.TicksPerSecond * 2;
        Task? _binding;

        // Counts data-plane attempts. A handshake that finishes after its room was left
        // carries an old number and is closed instead of becoming the current plane.
        readonly object _udpLock = new object();
        int _udpEpoch = 1;
        int _bindingEpoch;
        int _codecMismatchAnnounced;

        // ── Transport-mode bookkeeping ──────────────────────────────
        // The switch itself lives on VoiceConfig so it can be flipped per session;
        // these counters are what makes a required-but-missing UDP plane visible
        // instead of merely quiet.
        long _bindAttempts;
        string _lastBindHost = string.Empty;
        int _lastBindPort;
        long _framesRefused;
        long _udpOutageAnnounced;

        public VoiceChannelV2(VoiceConfig config)
        {
            _config = config;
            _gate.Enabled = config.EnableNoiseGate;
            if (config.NoiseGateThreshold > 0) _gate.Threshold = config.NoiseGateThreshold;
            _gate.Hangover = config.NoiseGateHangover;
            _field.MaxDistance = config.SpatialMaxDistance;
            _field.MinDistance = config.SpatialMinDistance;
        }

        /// <summary>Announces v2 support on the handshake URL.</summary>
        public string QueryParams
            => "&proto=2&codec=" + (_config.UseOpus ? CallumProtocol.CodecOpus : CallumProtocol.CodecPcm16)
               + "&frame_ms=" + _config.OpusFrameMilliseconds
               + "&spatial=" + (_config.EnableSpatialAudio ? 1 : 0);

        public bool Active { get; private set; }
        public bool HasUdp => _udp?.IsBound == true;
        public string TransportName => HasUdp ? "udp" : "websocket";

        /// <summary>
        /// The mode currently in force, read from the config on every decision so a
        /// <c>SetTransportMode</c> between joins takes effect without rebuilding this
        /// channel.
        /// </summary>
        public TransportMode Mode => _config.TransportMode;

        /// <summary>
        /// Audio frames dropped instead of put on the control connection because
        /// <see cref="TransportMode.Udp"/> was required and no UDP plane was up. This
        /// is the answer to "why does nobody hear me" on a UDP-only session.
        /// </summary>
        public long FramesRefused => Interlocked.Read(ref _framesRefused);

        /// <summary>How many UDP bind attempts this channel has made (0 = the token was never acted on).</summary>
        public int BindAttempts => (int)Interlocked.Read(ref _bindAttempts);

        /// <summary>Host of the last bind attempt — the override when one is pinned, else the advertised host.</summary>
        public string LastBindHost => _lastBindHost;

        /// <summary>Port of the last bind attempt — the override when one is pinned, else the advertised port.</summary>
        public int LastBindPort => _lastBindPort;

        /// <summary>Codec actually in use: the encoder the pinned room produced.</summary>
        public string CodecName => _encoder is null ? CallumProtocol.CodecPcm16 : CallumProtocol.CodecOpus;

        /// <summary>
        /// Codec this client is able to transmit, declared on the handshake before any
        /// room has pinned one. <see cref="CodecName"/> says nothing that early —
        /// the encoder only exists after the answer — so announcing it would tell the
        /// relay "pcm16" and let the first joiner pin a room the client never asked for.
        /// </summary>
        string WantedCodecName => _config.UseOpus ? CallumProtocol.CodecOpus : CallumProtocol.CodecPcm16;
        public NoiseGate Gate => _gate;
        public SpatialField Field => _field;
        public TimeSpan Latency { get; private set; }
        public string RoomCodec => _roomCodec;

        /// <summary>Decoded PCM for a peer, ready for the playback engine.</summary>
        public event Action<string, short[]>? PcmReady;
        /// <summary>A remote peer moved in the spatial field.</summary>
        public event Action<string, float, float, float>? PeerPositionChanged;
        /// <summary>The relay refused the v2 upgrade or the data plane failed.</summary>
        public event Action<string>? ChannelDegraded;
        /// <summary>The room members the relay named in its handshake / room-switch answer.</summary>
        public event Action<string[]>? PeersAnnounced;

        public void SetRoom(string roomId)
        {
            string next = roomId ?? string.Empty;
            if (next != _room) CloseUdp(); // that data plane was authenticated for the old room
            _room = next;
        }

        void CloseUdp()
        {
            UdpDataChannel? existing;
            lock (_udpLock)
            {
                _udpEpoch++;
                existing = _udp;
                _udp = null;
            }
            existing?.Dispose();
        }

        /// <summary>
        /// Pin the negotiated codec. The room's first joiner decides it, so a late
        /// joiner has to follow rather than insist: Opus and PCM frames never mix.
        /// </summary>
        public void ConfigureRoom(string? roomCodec)
        {
            _roomCodec = string.IsNullOrEmpty(roomCodec) ? CallumProtocol.CodecOpus : roomCodec!;
            bool wantOpus = _config.UseOpus && _roomCodec == CallumProtocol.CodecOpus;

            if (wantOpus && _encoder is null)
            {
                _encoder = new OpusEncoderPipeline(
                    sampleRate: _config.SampleRate,
                    frameMilliseconds: _config.OpusFrameMilliseconds,
                    bitrateBitsPerSecond: _config.OpusBitrate,
                    inbandFec: _config.EnableOpusFec,
                    expectedPacketLossPercent: _config.ExpectedPacketLossPercent,
                    dtx: _config.EnableOpusDtx,
                    complexity: _config.OpusComplexity);
            }
            else if (!wantOpus && _encoder is not null)
            {
                _encoder.Dispose();
                _encoder = null;
                ClearPeers();
            }

            // v2 framing carries PCM too, so the channel is live as soon as the
            // relay has answered the handshake with a codec.
            Active = true;
        }

        // ── Control channel ─────────────────────────────────────────

        public bool OnControlText(string json)
        {
            var msg = JsonFlat.Parse(json);
            if (!msg.IsValid) return false;

            switch (msg.GetString("type"))
            {
                case "udp_token":
                    _udpToken = msg.GetString("token");
                    _udpHost = msg.GetString("host");
                    _udpPort = msg.GetInt("port");
                    ConfigureRoom(msg.GetString("room_codec", _roomCodec));
                    // The server renews a token before it expires, so a later push only needs to be
                    // remembered: re-binding a socket that already authenticated would drop audio for
                    // no benefit. Bind on the first token, or after an attempt that failed.
                    _binding = TryBindUdpAsync();
                    return true;

                case "hello_ack":
                case "join_ack":
                    if (msg.Has("codec")) ConfigureRoom(msg.GetString("codec"));
                    // The relay names the room's members in this answer. Without it a peer
                    // only becomes visible once its audio arrives, so a room where nobody is
                    // talking reads as "no peers" on .NET while a browser lists them fine.
                    // An ack that answers a room this client already left must not repopulate
                    // the list, so the room it echoes is checked when it carries one.
                    if (!string.IsNullOrEmpty(_room) && (!msg.Has("room") || msg.GetString("room") == _room))
                        PeersAnnounced?.Invoke(msg.GetStringArray("peers"));
                    if (!string.IsNullOrEmpty(_udpToken)) _binding = TryBindUdpAsync();
                    return true;

                case "pong":
                    if (_pingSentTicks != 0)
                    {
                        Latency = TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - _pingSentTicks));
                        ReportLatency();
                        _pingSentTicks = 0;
                    }
                    return true;

                case "error":
                    ChannelDegraded?.Invoke(msg.GetString("error", "server rejected v2")!);
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// The relay cannot see a round trip it did not serve: a pong only tells the
        /// client how long its own packet took. The measured number is therefore sent
        /// back on the control channel, where the live dashboard shows it as this
        /// peer's RTT. Throttled because latency probes run on a timer.
        /// </summary>
        void ReportLatency()
        {
            var send = _sendControl;
            long microseconds = (long)(Latency.TotalSeconds * 1000000);
            if (send == null || microseconds <= 0) return;

            long now = DateTime.UtcNow.Ticks;
            if (now - _lastStatsTicks < StatsReportIntervalTicks) return;
            _lastStatsTicks = now;
            _ = send("{\"type\":\"stats\",\"rtt_us\":" + microseconds + "}");
        }

        /// <summary>Declares v2 intent so the relay pins the room codec and issues a UDP token.</summary>
        public async Task AnnounceAsync(Func<string, Task> sendText)
        {
            string hello = "{\"type\":\"hello\",\"proto\":2"
                + ",\"codec\":" + JsonFlat.Quote(WantedCodecName)
                + ",\"frame_ms\":" + _config.OpusFrameMilliseconds
                + ",\"spatial\":" + (_config.EnableSpatialAudio ? "true" : "false")
                + ",\"bitrate_bps\":" + _config.OpusBitrate
                + ",\"client_ts_ns\":" + ((DateTime.UtcNow - UnixEpoch).Ticks * 100)
                + "}";
            _sendControl = sendText;
            await sendText(hello).ConfigureAwait(false);

            // The token usually arrives while the client is still in the lobby, so the join
            // is what brings the data plane up. The relay waits for the join.
            if (!string.IsNullOrEmpty(_udpToken)) _binding = TryBindUdpAsync();
        }

        async Task TryBindUdpAsync()
        {
            // WebSocket mode: the token is stored and never turned into a socket, so no UDP
            // port is ever opened or probed.
            if (_config.TransportMode == TransportMode.WebSocket) return;

            // The endpoint actually used: a pinned host/port wins over what the relay
            // advertised, because the measured deployment serves the control plane behind
            // a domain and reverse proxy while UDP answers only on the raw public IP.
            // Empty/0 override means "trust the relay".
            string host = string.IsNullOrEmpty(_config.UdpHostOverride) ? _udpHost ?? string.Empty : _config.UdpHostOverride;
            int port = _config.UdpPortOverride > 0 ? _config.UdpPortOverride : _udpPort;
            bool required = _config.TransportMode == TransportMode.Udp;

            if (string.IsNullOrEmpty(_udpToken) || string.IsNullOrEmpty(host) || port == 0)
            {
                // Nothing to bind to. On Auto that is simply "stay on WebSocket"; a caller
                // that required UDP hears about it as soon as a frame is refused.
                if (required) ReportUdpOutage("the relay issued no usable udp endpoint");
                return;
            }
            if (string.IsNullOrEmpty(_room) || string.IsNullOrEmpty(_config.PeerId)) return;

            int epoch;
            string room = _room;
            UdpDataChannel? dead;
            lock (_udpLock)
            {
                if (HasUdp || _bindingEpoch == _udpEpoch) return;
                epoch = _bindingEpoch = _udpEpoch;
                dead = _udp; // failed earlier in this room
                _udp = null;
            }
            dead?.Dispose();

            // Recorded before the first await so a caller (and the harness) can see the
            // decision the moment the token is handled, without a live relay.
            Interlocked.Increment(ref _bindAttempts);
            _lastBindHost = host;
            _lastBindPort = port;

            var channel = new UdpDataChannel();
            channel.AudioReceived += (peer, seq, frame, off, len) => HandleAudioPayload(peer, seq, frame, off, len);
            channel.SpatialReceived += OnSpatialPayload;
            channel.RoundTripMeasured += rtt => { Latency = rtt; ReportLatency(); };
            channel.Failed += reason =>
            {
                bool wasCarrying;
                lock (_udpLock)
                {
                    if (epoch != _udpEpoch) return; // that room was left already
                    wasCarrying = ReferenceEquals(_udp, channel);
                    if (wasCarrying) _udp = null;
                }
                if (wasCarrying)
                {
                    // It was working and died (network change): ask for one fresh attempt. If that
                    // fails too, the relay's next renewed token tries again.
                    channel.Dispose();
                    RequestToken();
                }
                ChannelDegraded?.Invoke("udp: " + reason);
            };

            try
            {
                bool ok = await channel.BindAsync(host, port, _udpToken!, room, _config.PeerId,
                    CodecName, _config.OpusFrameMilliseconds, _config.EnableSpatialAudio,
                    TimeSpan.FromSeconds(_config.UdpHandshakeTimeoutSeconds)).ConfigureAwait(false);

                bool current;
                lock (_udpLock)
                {
                    current = epoch == _udpEpoch;
                    ok = ok && current && channel.IsBound;
                    if (ok) _udp = channel;
                }

                if (ok)
                {
                    Interlocked.Exchange(ref _udpOutageAnnounced, 0); // re-armed for the next outage
                }
                else
                {
                    channel.Dispose();
                    if (required && current) ReportUdpOutage("handshake to " + host + ":" + port + " did not complete");
                }
            }
            catch (Exception ex)
            {
                // A lost data plane is survivable on Auto: audio keeps flowing over the
                // control connection in the exact same v2 framing. On Udp it is not —
                // nothing is sent, so the outage is announced rather than going quiet.
                ChannelDegraded?.Invoke("udp bind failed: " + ex.Message);
                channel.Dispose();
                if (required) ReportUdpOutage("bind to " + host + ":" + port + " threw " + ex.Message);
            }
            finally
            {
                lock (_udpLock) if (_bindingEpoch == epoch) _bindingEpoch = 0;
            }
        }

        async void RequestToken()
        {
            var send = _sendControl;
            if (send == null) return;
            try { await send("{\"type\":\"udp_token_refresh\"}").ConfigureAwait(false); }
            catch (Exception) { /* the control connection reports its own failure */ }
        }

        /// <summary>
        /// Announce that UDP was required and is not carrying audio. The mode name is in
        /// the reason because this is a configuration outcome, not a network accident: a
        /// caller that asked for UDP and gets none has to be able to tell that apart from
        /// an Auto session quietly riding WebSocket. Fires once per outage — the frame
        /// counter carries the rest — and a successful bind re-arms it.
        /// </summary>
        void ReportUdpOutage(string detail)
        {
            long refused = Interlocked.Read(ref _framesRefused);
            if (Interlocked.Exchange(ref _udpOutageAnnounced, 1) != 0) return;
            ChannelDegraded?.Invoke("transport mode \"udp\" requires the UDP data plane: " + detail
                + (refused > 0 ? ", " + refused + " audio frame(s) refused so far" : string.Empty));
        }

        // ── Binary frames ───────────────────────────────────────────

        /// <summary>
        /// Consume a binary frame. Returns false for legacy v1 payloads so the
        /// caller can still talk to a server that predates protocol v2.
        /// </summary>
        public bool TryHandleBinary(byte[] data) => TryHandleBinary(data, 0, data?.Length ?? 0);

        /// <summary>
        /// Consume a frame held in a shared receive buffer, so callers do not copy
        /// every datagram before deciding whether it is v2.
        /// </summary>
        public bool TryHandleBinary(byte[] data, int offset, int count)
        {
            if (data is null || count <= 0 || offset + count > data.Length) return false;
            if (!CallumProtocol.TryDecode(new ReadOnlySpan<byte>(data, offset, count), out var pkt)) return false;
            if (pkt.PeerId == _config.PeerId) return true;

            switch (pkt.Type)
            {
                case CallumProtocol.TypeAudio:
                    if (!CallumProtocol.TryReadAudioSeq(pkt.Payload, out uint seq, out var frame)) return true;
                    HandleAudioPayload(pkt.PeerId, seq, ToArray(frame), 0, frame.Length);
                    return true;

                case CallumProtocol.TypeSpatial:
                    OnSpatialPayload(pkt.PeerId, pkt.Payload);
                    return true;

                case CallumProtocol.TypeAck:
                    var ack = JsonFlat.Parse(Encoding.UTF8.GetString(pkt.Payload, 0, Math.Min(pkt.Payload.Length, 4096)));
                    if (ack.Has("codec")) ConfigureRoom(ack.GetString("codec"));
                    return true;

                case CallumProtocol.TypeError:
                    ChannelDegraded?.Invoke(Encoding.UTF8.GetString(pkt.Payload, 0, Math.Min(pkt.Payload.Length, 4096)));
                    return true;

                default:
                    return true;
            }
        }

        static byte[] ToArray(ReadOnlySpan<byte> span)
        {
            var arr = new byte[span.Length];
            span.CopyTo(arr);
            return arr;
        }

        void HandleAudioPayload(string peerId, uint seq, byte[] payload, int offset, int count)
        {
            if (count <= 0) return;

            // The room decides what arrives, whatever this client is able to send.
            if (_roomCodec != CallumProtocol.CodecOpus)
            {
                int samples = count / 2;
                if (samples == 0) return;
                var pcm = new short[samples];
                Buffer.BlockCopy(payload, offset, pcm, 0, samples * 2);
                PcmReady?.Invoke(peerId, pcm);
                return;
            }

            var decoder = _decoders.GetOrAdd(peerId,
                _ => new OpusFrameDecoder(_config.SampleRate, _config.OpusFrameMilliseconds));
            var decoded = decoder.Decode(seq, payload, offset, count);
            if (decoded.Length > 0) PcmReady?.Invoke(peerId, decoded);
        }

        void OnSpatialPayload(string peerId, byte[] payload)
        {
            if (payload.Length == 0 || payload.Length > 4096) return;
            var pos = JsonFlat.Parse(Encoding.UTF8.GetString(payload, 0, payload.Length));
            if (!pos.IsValid) return;

            PeerPositionChanged?.Invoke(peerId,
                pos.GetFloat("x"), pos.GetFloat("y"), pos.GetFloat("z"));
        }

        // ── Sending ─────────────────────────────────────────────────

        /// <summary>
        /// Send captured microphone audio. Returns true when v2 owns the frame;
        /// false tells <see cref="VoiceClient"/> to fall back to legacy PCM.
        /// </summary>
        public bool TrySendCaptured(short[] samples, Func<byte[], Task> sendOverWebSocket)
        {
            if (!Active) return false;
            _ = SendCapturedAsync(samples, sendOverWebSocket);
            return true;
        }

        /// <summary>
        /// Awaitable form of <see cref="TrySendCaptured"/>: one frame at a time, so
        /// a caller that already holds its socket lock does not race itself.
        /// </summary>
        public async Task<bool> SendCapturedAsync(short[] samples, Func<byte[], Task> sendOverWebSocket)
        {
            if (!Active) return false;
            if (samples.Length == 0) return true;

            // The gate runs before the encoder so silence costs no bandwidth and
            // the receiver keeps its comfort-noise / DTX state.
            if (_gate.Enabled && !_gate.ShouldTransmit(samples, samples.Length)) return true;

            if (_encoder is null)
            {
                if (_roomCodec == CallumProtocol.CodecOpus)
                {
                    // PCM in an Opus room would be noise to every other peer.
                    if (Interlocked.Exchange(ref _codecMismatchAnnounced, 1) == 0)
                        ChannelDegraded?.Invoke("the room uses opus and UseOpus is off; microphone not transmitted");
                    return true;
                }
                var bytes = new byte[samples.Length * 2];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                await EmitAsync(bytes, 0, bytes.Length, sendOverWebSocket).ConfigureAwait(false);
                return true;
            }

            // Encode hands out slices of one reusable buffer, so every frame is
            // copied before the first await could let it be overwritten.
            var frames = new List<byte[]>(2);
            _encoder.Encode(samples, samples.Length, frame =>
            {
                var copy = new byte[frame.Count];
                Buffer.BlockCopy(frame.Array!, frame.Offset, copy, 0, frame.Count);
                frames.Add(copy);
            });

            for (int i = 0; i < frames.Count; i++)
                await EmitAsync(frames[i], 0, frames[i].Length, sendOverWebSocket).ConfigureAwait(false);
            return true;
        }

        async Task EmitAsync(byte[] frame, int offset, int count, Func<byte[], Task> sendOverWebSocket)
        {
            uint seq = ++_sendSeq;
            var udp = _udp;

            if (udp?.IsBound == true)
            {
                await udp.SendAudioAsync(seq, frame, offset, count).ConfigureAwait(false);
                return;
            }

            // Required-UDP: the control connection does not carry audio in this mode, so
            // the frame is dropped where the caller can see it — counted, and announced
            // once — instead of silently travelling over TCP. The sequence number still
            // advances: a peer's decoder must not read a mode decision as packet loss.
            if (_config.TransportMode == TransportMode.Udp)
            {
                Interlocked.Increment(ref _framesRefused);
                ReportUdpOutage("no UDP data plane is up ("
                    + (Interlocked.Read(ref _bindAttempts) == 0
                        ? "no token acted on"
                        : "bound to " + _lastBindHost + ":" + _lastBindPort + " is not up") + ")");
                return;
            }

            var payload = new byte[CallumProtocol.SeqHeaderBytes + count];
            BinaryPrimitives.WriteUInt32BigEndian(payload, seq);
            Buffer.BlockCopy(frame, offset, payload, CallumProtocol.SeqHeaderBytes, count);

            await SendOverControlAsync(CallumProtocol.Encode(
                CallumProtocol.TypeAudio, _room, _config.PeerId, payload), sendOverWebSocket).ConfigureAwait(false);
        }

        // One WebSocket write at a time: a 20 ms capture can encode several frames
        // and ClientWebSocket rejects concurrent sends on the same socket.
        async Task SendOverControlAsync(byte[] packet, Func<byte[], Task> sendOverWebSocket)
        {
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try { await sendOverWebSocket(packet).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }

        /// <summary>
        /// Publish where the local listener is. Remote peers mix against this
        /// position, which is what turns the room into a spatial field.
        /// </summary>
        public async Task PublishPositionAsync(float x, float y, float z, float gain,
            Func<byte[], Task> sendOverWebSocket)
        {
            _field.X = x; _field.Y = y; _field.Z = z;
            if (!_config.EnableSpatialAudio) return;

            var udp = _udp;
            if (udp?.IsBound == true)
            {
                await udp.SendSpatialAsync(x, y, z, gain).ConfigureAwait(false);
                return;
            }

            string json = "{\"x\":" + JsonFlat.Number(x)
                + ",\"y\":" + JsonFlat.Number(y)
                + ",\"z\":" + JsonFlat.Number(z)
                + ",\"gain\":" + JsonFlat.Number(gain) + "}";

            await SendOverControlAsync(CallumProtocol.Encode(CallumProtocol.TypeSpatial, _room, _config.PeerId,
                Encoding.UTF8.GetBytes(json)), sendOverWebSocket).ConfigureAwait(false);
        }

        public async Task MeasureLatencyAsync(Func<string, Task> sendText)
        {
            var udp = _udp;
            if (udp?.IsBound == true)
            {
                // The keepalive ping already feeds RoundTripMeasured.
                Latency = udp.Rtt;
                return;
            }

            _pingSentTicks = DateTime.UtcNow.Ticks;
            await sendText("{\"type\":\"ping\",\"ts_ns\":" + (_pingSentTicks * 100) + "}").ConfigureAwait(false);
        }

        /// <summary>Frames the sequence numbers say never arrived, summed across peers.</summary>
        public long PacketsLost
        {
            get
            {
                long lost = 0;
                foreach (var decoder in _decoders.Values) lost += decoder.LostFrames;
                return lost;
            }
        }

        /// <summary>Gap frames the decoder filled, from FEC where the sender carried it.</summary>
        public long FramesConcealed
        {
            get
            {
                long concealed = 0;
                foreach (var decoder in _decoders.Values) concealed += decoder.ConcealedFrames;
                return concealed;
            }
        }

        /// <summary>Per-peer gains for a source position, used to place a stream in the field.</summary>
        public SpatialGains GainsFor(float x, float y, float z, float sourceGain = 1f)
            => _field.GainsFor(x, y, z, sourceGain);

        /// <summary>Arriving packets the codec could not read at all, summed across peers.</summary>
        public long CorruptFrames
        {
            get
            {
                long corrupt = 0;
                foreach (var decoder in _decoders.Values) corrupt += decoder.RejectedPackets;
                return corrupt;
            }
        }

        public void ForgetPeer(string peerId)
        {
            if (_decoders.TryRemove(peerId, out var decoder)) decoder.Dispose();
        }

        public void ClearPeers()
        {
            foreach (var d in _decoders.Values) d.Dispose();
            _decoders.Clear();
        }

        public void Dispose()
        {
            CloseUdp();
            _encoder?.Dispose();
            _encoder = null;
            ClearPeers();
            Active = false;
        }
    }
}
