using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Callum.Voice.Wire;

namespace Callum.Voice.Tests;

/// <summary>A local relay that can refuse upgrades and drop its clients.</summary>
sealed class FakeRelay : IDisposable
{
    readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
    readonly List<TcpClient> _connections = new();
    readonly ConcurrentQueue<int> _refusals = new();
    int _requests;

    public ConcurrentQueue<string> Received { get; } = new();
    public ConcurrentQueue<string> Urls { get; } = new();
    public List<WebSocket> Sockets { get; } = new();
    public int Requests => Volatile.Read(ref _requests);
    public string Address { get; }

    public FakeRelay()
    {
        _tcp.Start();
        Address = "127.0.0.1:" + ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    /// <summary>HTTP statuses for the next upgrades.</summary>
    public void Refuse(params int[] statuses)
    {
        foreach (int status in statuses) _refusals.Enqueue(status);
    }

    public int Count(string type) => Received.Count(m => m.Contains($"\"type\":\"{type}\""));

    public Task SayAsync(string json) => Sockets[^1].SendAsync(
        Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Cut the newest connection without a WebSocket close.</summary>
    public void Drop() => _connections[^1].Close();

    async Task AcceptAsync()
    {
        try
        {
            while (true) await UpgradeAsync(await _tcp.AcceptTcpClientAsync());
        }
        catch (Exception) { /* stopped */ }
    }

    async Task UpgradeAsync(TcpClient connection)
    {
        var stream = connection.GetStream();
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
        var lines = head.ToString().Split("\r\n");
        Urls.Enqueue(lines[0]);

        if (_refusals.TryDequeue(out int status))
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} Refused\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            connection.Close();
            Interlocked.Increment(ref _requests);
            return;
        }

        string key = lines.First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
        string accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        _connections.Add(connection);
        var socket = WebSocket.CreateFromStream(stream, isServer: true, null, TimeSpan.Zero);
        Sockets.Add(socket);
        Interlocked.Increment(ref _requests);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
        _ = ReadAsync(socket);
    }

    async Task ReadAsync(WebSocket socket)
    {
        var buffer = new byte[65536];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Text)
                    Received.Enqueue(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
        }
        catch (Exception) { /* dropped */ }
    }

    public void Dispose()
    {
        _tcp.Stop();
        foreach (var connection in _connections) connection.Close();
    }
}

/// <summary>The UDP side: answers handshakes, optionally ignoring the first ones.</summary>
sealed class FakeUdpRelay : IDisposable
{
    readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    IPEndPoint? _client;

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public ConcurrentQueue<CallumPacket> Packets { get; } = new();
    public int Lose { get; set; }

    public FakeUdpRelay() => _ = RunAsync();

    public int Count(byte type) => Packets.Count(p => p.Type == type);

    async Task RunAsync()
    {
        try
        {
            while (true)
            {
                var datagram = await _udp.ReceiveAsync();
                if (!CallumProtocol.TryDecode(datagram.Buffer, out var packet)) continue;
                Packets.Enqueue(packet);
                if (packet.Type != CallumProtocol.TypeHandshake || Lose-- > 0) continue;
                _client = datagram.RemoteEndPoint;
                Send(CallumProtocol.TypeAck, packet.RoomId, "{\"proto\":2,\"codec\":\"pcm16\",\"peers\":[]}");
            }
        }
        catch (Exception) { /* closed */ }
    }

    public void Send(byte type, string room, string body)
    {
        var bytes = CallumProtocol.Encode(type, room, "me", Encoding.UTF8.GetBytes(body));
        _udp.Send(bytes, bytes.Length, _client!);
    }

    public void Dispose() => _udp.Dispose();
}

sealed class SilentAudio : IAudioEngine
{
    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;
    public int SampleRate => 48_000;
    public ConcurrentQueue<short[]> Played { get; } = new();

    public void Speak(short[] samples) => AudioCaptured?.Invoke(samples);
    public void Break(string message) => ErrorOccurred?.Invoke(message);
    public Task<bool> RequestMicrophonePermission() => Task.FromResult(true);
    public void StartCapture() { }
    public void StopCapture() { }
    public void StartPlayback() { }
    public void StopPlayback() { }
    public void EnqueuePeerAudio(string peerId, short[] samples) => Played.Enqueue(samples);
    public void RemovePeer(string peerId) { }
    public void ClearPeers() { }
    public void SetPlaybackVolume(float volume) { }
    public void KeepScreenAwake() { }
    public void ReleaseScreenAwake() { }
    public void Dispose() { }
}
