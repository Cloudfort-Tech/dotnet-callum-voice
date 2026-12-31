using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Callum.Voice.Wire;

namespace Callum.Voice.Transport
{
    /// <summary>
    /// The UDP data plane. A short-lived token issued on the WebSocket control
    /// channel authenticates these datagrams, so voice travels without WebSocket
    /// framing or TCP head-of-line blocking while still being billed and gated
    /// by the account's plan.
    /// </summary>
    public sealed class UdpDataChannel : IDisposable
    {
        public event Action<string, uint, byte[], int, int>? AudioReceived;
        public event Action<string, byte[]>? SpatialReceived;
        public event Action<TimeSpan>? RoundTripMeasured;
        public event Action<string>? Failed;
        public event Action<string, string[]>? Acknowledged;

        /// <summary>RTT as last measured on the data plane (0 until the first pong).</summary>
        public TimeSpan Rtt { get; private set; }

        public bool IsBound { get; private set; }

        readonly UdpClient _socket;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        readonly ConcurrentDictionary<uint, byte> _seenPing = new ConcurrentDictionary<uint, byte>();
        string _token = string.Empty;
        string _room = string.Empty;
        string _peer = string.Empty;
        IPEndPoint _server = null!;
        uint _pingSeq;
        Timer? _keepalive;
        int _failed;
        int _disposed;
        long _lastReceivedTicks;

        /// <summary>The handshake is a single datagram, so it is repeated until it is answered.</summary>
        static readonly TimeSpan HandshakeResend = TimeSpan.FromMilliseconds(700);

        /// <summary>Every ping is answered; this long without any datagram means the path is gone.</summary>
        static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(25);

        public UdpDataChannel()
        {
            // Bound from the start: receiving begins before the first send would bind it.
            _socket = new UdpClient(0, AddressFamily.InterNetwork);
            _socket.Client.ReceiveBufferSize = 256 * 1024;
        }

        /// <summary>
        /// Bind, authenticate, and start receiving. Throws if the server refuses
        /// the token, so the caller can fall back to the WebSocket transport.
        /// </summary>
        public async Task<bool> BindAsync(string host, int port, string token, string room, string peerId,
                                          string codec, int frameMs, bool spatial, TimeSpan timeout)
        {
            _token = token;
            _room = room;
            _peer = peerId;

            var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            if (addresses.Length == 0) throw new InvalidOperationException($"dns: no A record for {host}");
            // The socket is IPv4: a real IPv6 address cannot be mapped onto it.
            var address = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
            _server = new IPEndPoint(MapToIPv4(address), port);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _handshakeResult = tcs;

            _socket.Client.ReceiveTimeout = 0;
            ReceiveLoop();

            var hs = new StringBuilder("{")
                .Append("\"token\":").Append(JsonFlat.Quote(token)).Append(",")
                .Append("\"room\":").Append(JsonFlat.Quote(room)).Append(",")
                .Append("\"peer\":").Append(JsonFlat.Quote(peerId)).Append(",")
                .Append("\"proto\":2,\"codec\":").Append(JsonFlat.Quote(codec)).Append(",")
                .Append("\"frame_ms\":").Append(frameMs).Append(",")
                .Append("\"spatial\":").Append(spatial ? "true" : "false").Append(",")
                .Append("\"client_ts_ns\":").Append((DateTime.UtcNow - UnixEpoch).Ticks * 100)
                .Append('}');

            var handshake = CallumProtocol.Encode(CallumProtocol.TypeHandshake, room, peerId,
                Encoding.UTF8.GetBytes(hs.ToString()));

            var deadline = DateTime.UtcNow + timeout;
            while (!tcs.Task.IsCompleted && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _failed) == 0)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                await SendAsync(handshake).ConfigureAwait(false);
                await Task.WhenAny(tcs.Task, Task.Delay(left < HandshakeResend ? left : HandshakeResend)).ConfigureAwait(false);
            }

            bool ok = Volatile.Read(ref _failed) == 0 && tcs.Task.IsCompleted && await tcs.Task.ConfigureAwait(false);
            if (!ok)
            {
                Fail("udp handshake timed out");
                return false;
            }

            Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
            _keepalive = new Timer(_ => _ = KeepaliveAsync(), null,
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            return true;
        }

        /// <summary>
        /// Take the channel out of service and say why, once. A channel that was closed
        /// on purpose has not failed.
        /// </summary>
        void Fail(string reason)
        {
            IsBound = false;
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Interlocked.Exchange(ref _failed, 1) != 0) return;
            Failed?.Invoke(reason);
        }

        TaskCompletionSource<bool>? _handshakeResult;
        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        async Task KeepaliveAsync()
        {
            if (!IsBound) return;
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReceivedTicks) > SilenceLimit.Ticks)
            {
                Fail("udp went silent");
                return;
            }
            try
            {
                uint seq = ++_pingSeq;
                long ts = (long)(DateTime.UtcNow - UnixEpoch).TotalMilliseconds * 1_000_000L;
                var payload = new byte[8];
                for (int i = 7; i >= 0; i--) { payload[i] = (byte)(ts & 0xFF); ts >>= 8; }
                await SendAsync(CallumProtocol.Encode(CallumProtocol.TypePing, _room, _peer, payload)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail("udp keepalive failed: " + ex.Message);
            }
        }

        void ReceiveLoop()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        UdpReceiveResult result;
                        try { result = await _socket.ReceiveAsync().ConfigureAwait(false); }
                        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                        {
                            // Windows reports an ICMP answer to an earlier send here; the socket is fine.
                            continue;
                        }
                        Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
                        if (!CallumProtocol.TryDecode(result.Buffer, out var pkt)) continue;
                        Handle(pkt);
                    }
                }
                catch (ObjectDisposedException) { }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Fail("udp receive failed: " + ex.Message);
                }
            }, _cts.Token);
        }

        void Handle(CallumPacket pkt)
        {
            switch (pkt.Type)
            {
                case CallumProtocol.TypeAck:
                    var tcs = Interlocked.Exchange(ref _handshakeResult, null);
                    if (tcs != null)
                    {
                        IsBound = true;
                        var ack = JsonFlat.Parse(UTF8(pkt.Payload));
                        Acknowledged?.Invoke(ack.GetString("codec", "pcm16")!, ack.GetStringArray("peers"));
                        tcs.TrySetResult(true);
                    }
                    break;

                case CallumProtocol.TypeAudio:
                    if (!CallumProtocol.TryReadAudioSeq(pkt.Payload, out uint seq, out var frameSpan)) return;
                    var frame = frameSpan.ToArray();
                    AudioReceived?.Invoke(pkt.PeerId, seq, frame, 0, frame.Length);
                    break;

                case CallumProtocol.TypeSpatial:
                    SpatialReceived?.Invoke(pkt.PeerId, pkt.Payload);
                    break;

                case CallumProtocol.TypePong:
                    if (pkt.Payload.Length >= 8)
                    {
                        long clientTs = ReadInt64(pkt.Payload, 0);
                        Rtt = TimeSpan.FromTicks(Math.Max(0,
                            (DateTime.UtcNow - UnixEpoch).Ticks - clientTs / 100));
                        RoundTripMeasured?.Invoke(Rtt);
                    }
                    break;

                case CallumProtocol.TypeError:
                    string msg = Encoding.UTF8.GetString(pkt.Payload);
                    // After the handshake this means the relay no longer knows the session:
                    // nothing sent here is heard any more.
                    Fail(msg);
                    var pending = Interlocked.Exchange(ref _handshakeResult, null);
                    pending?.TrySetResult(false);
                    break;
            }
        }

        public Task SendAudioAsync(uint seq, byte[] frame, int offset, int count)
        {
            if (!IsBound) return Task.CompletedTask;
            var payload = new byte[CallumProtocol.SeqHeaderBytes + count];
            uint be = seq;
            for (int i = 3; i >= 0; i--) { payload[i] = (byte)(be & 0xFF); be >>= 8; }
            Array.Copy(frame, offset, payload, CallumProtocol.SeqHeaderBytes, count);
            return SendOrFailAsync(CallumProtocol.Encode(CallumProtocol.TypeAudio, _room, _peer, payload));
        }

        public Task SendSpatialAsync(float x, float y, float z, float gain)
        {
            if (!IsBound) return Task.CompletedTask;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string json = $"{{\"x\":{x.ToString("0.####", ci)},\"y\":{y.ToString("0.####", ci)},\"z\":{z.ToString("0.####", ci)},\"gain\":{gain.ToString("0.###", ci)}}}";
            return SendOrFailAsync(CallumProtocol.Encode(CallumProtocol.TypeSpatial, _room, _peer, Encoding.UTF8.GetBytes(json)));
        }

        async Task SendAsync(byte[] packet)
        {
            await _socket.SendAsync(packet, packet.Length, _server).ConfigureAwait(false);
        }

        async Task SendOrFailAsync(byte[] packet)
        {
            try { await SendAsync(packet).ConfigureAwait(false); }
            catch (Exception ex) { Fail("udp send failed: " + ex.Message); }
        }

        public void Close()
        {
            if (!IsBound) return;
            IsBound = false;
            var bye = CallumProtocol.Encode(CallumProtocol.TypeBye, _room, _peer, Array.Empty<byte>());
            try { _socket.Client.SendTo(bye, _server); }
            catch { /* best effort */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Close();
            _keepalive?.Dispose();
            _cts.Cancel();
            _socket.Close();
            IsBound = false;
        }

        static IPAddress MapToIPv4(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork) return address;
            var bytes = address.GetAddressBytes();
            // Dual-stack endpoints resolve as ::ffff:a.b.c.d; UdpClient here is IPv4.
            if (bytes.Length == 16)
            {
                var v4 = new byte[4];
                Array.Copy(bytes, 12, v4, 0, 4);
                return new IPAddress(v4);
            }
            return address;
        }

        static long ReadInt64(byte[] data, int offset)
        {
            long value = 0;
            for (int i = 0; i < 8; i++) value = (value << 8) | data[offset + i];
            return value;
        }

        static string UTF8(byte[] payload)
            => System.Text.Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, MaxJsonBytes));

        const int MaxJsonBytes = 8192;

    }
}
