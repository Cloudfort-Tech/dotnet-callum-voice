using System.Collections.Concurrent;
using System.Net.WebSockets;
using Callum.Voice.Wire;
using Xunit;

namespace Callum.Voice.Tests;

/// <summary>Runs the real client against a local relay that drops and refuses it.</summary>
public sealed class ConnectionTests : IDisposable
{
    readonly FakeRelay _relay = new();
    readonly SilentAudio _audio = new();
    readonly VoiceConfig _config;
    readonly VoiceClient _client;
    readonly ConcurrentQueue<string> _events = new();

    public ConnectionTests()
    {
        _config = new VoiceConfig
        {
            Server = _relay.Address,
            ApiKey = "test-key",
            PeerId = "me",
            UseOpus = false,
            EnableNoiseGate = false,
            ReconnectDelay = TimeSpan.FromMilliseconds(20),
            MaxReconnectAttempts = 3,
        };
        _client = new VoiceClient(_config, _audio);
        _client.AuthFailed += _ => _events.Enqueue("auth");
        _client.TransportDegraded += r => _events.Enqueue("degraded " + r);
        _client.Error += ex => _events.Enqueue("error " + ex.Message);
    }

    public void Dispose()
    {
        _client.Dispose();
        _relay.Dispose();
    }

    async Task Until(string what, Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "timed out waiting for " + what + ": " + string.Join("; ", _events));
            await Task.Delay(5);
        }
    }

    async Task JoinGame()
    {
        await _client.ConnectAsync();
        await _client.JoinRoomAsync("game");
        await _client.EnableMicAsync();
        await Until("join", () => _relay.Count("join") == 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedAttemptsAreRetriedAndTheRoomIsRemembered(bool politely)
    {
        await JoinGame();
        _relay.Refuse(503, 503);
        if (politely)
            await _relay.Sockets[0].CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", default);
        else
            _relay.Drop();

        await Until("rejoin", () => _relay.Count("join") == 2 && _client.IsMicEnabled);
        Assert.True(_client.IsInRoom);
        Assert.Equal("game", _client.CurrentRoom);
        Assert.Equal(4, _relay.Requests);
    }

    [Fact]
    public async Task ItGivesUpAfterTheConfiguredAttempts()
    {
        await JoinGame();
        _relay.Refuse(503, 503, 503, 503);
        _relay.Drop();
        await Until("attempts", () => _relay.Requests == 4);
        await Task.Delay(150);
        Assert.Equal(4, _relay.Requests);
        Assert.Equal(VoiceClientState.Disconnected, _client.State);
    }

    [Fact]
    public async Task DisconnectCancelsAPendingReconnectAndConnectWorksAgain()
    {
        _config.ReconnectDelay = TimeSpan.FromMilliseconds(150);
        await JoinGame();
        _relay.Drop();
        await Until("reconnecting", () => _client.State == VoiceClientState.Reconnecting);
        Assert.False(_client.IsConnected);
        _client.Disconnect();
        await Task.Delay(300);
        Assert.Equal(1, _relay.Requests);
        Assert.True(_config.AutoReconnect);

        await _client.ConnectAsync();
        Assert.True(_client.IsConnected);
        Assert.False(_client.IsInRoom);
        Assert.Contains("proto=2", _relay.Urls.Last());
    }

    [Fact]
    public async Task ARefusedKeyIsNotRetried()
    {
        await JoinGame();
        _relay.Refuse(401);
        _relay.Drop();
        await Until("auth failure", () => _events.Contains("auth"));
        await Task.Delay(100);
        Assert.Equal(2, _relay.Requests);
        Assert.Equal(VoiceClientState.Disconnected, _client.State);
    }

    [Fact]
    public async Task TheConnectTokenLimitsOnlyTheAttempt()
    {
        using var limit = new CancellationTokenSource();
        await _client.ConnectAsync(limit.Token);
        limit.Cancel();
        await Task.Delay(50);
        Assert.True(_client.IsConnected);
    }

    [Fact]
    public async Task LeavingTellsTheRelayButSwitchingRoomsOnlyJoins()
    {
        await JoinGame();
        await _client.JoinRoomAsync("other");
        await Until("switch", () => _relay.Count("join") == 2);
        Assert.Equal(0, _relay.Count("leave"));
        await _client.LeaveRoomAsync();
        await Until("leave", () => _relay.Count("leave") == 1);
    }

    [Fact]
    public async Task ARefusedJoinIsUndoneAndReported()
    {
        await JoinGame();
        await _relay.SayAsync("{\"type\":\"error\",\"request\":\"join\",\"room\":\"game\",\"error\":\"room full\"}");
        await Until("error", () => _events.Any(e => e.Contains("room full")));
        Assert.False(_client.IsInRoom);
        Assert.True(_client.IsConnected);
    }

    [Fact]
    public async Task ATokenFromTheLobbyBringsUdpUpOnJoinAndADeadPathIsRebuilt()
    {
        using var udp = new FakeUdpRelay { Lose = 1 };
        string token = $"{{\"type\":\"udp_token\",\"token\":\"t\",\"host\":\"127.0.0.1\",\"port\":{udp.Port},\"room_codec\":\"pcm16\"}}";
        await _client.ConnectAsync();
        await Until("socket", () => _relay.Sockets.Count == 1);
        await _relay.SayAsync(token);
        await Task.Delay(50);
        await _client.JoinRoomAsync("game");
        await Until("udp in spite of a lost handshake", () => _client.IsUsingUdp);
        Assert.Equal(2, udp.Count(CallumProtocol.TypeHandshake));

        await _client.EnableMicAsync();
        _audio.Speak(new short[960]);
        await Until("audio over udp", () => udp.Count(CallumProtocol.TypeAudio) == 1);

        udp.Send(CallumProtocol.TypeError, "game", "unauthenticated: send handshake first");
        await Until("token request", () => _relay.Count("udp_token_refresh") == 1);
        Assert.False(_client.IsUsingUdp);
        await _relay.SayAsync(token);
        await Until("udp again", () => _client.IsUsingUdp);

        await _client.LeaveRoomAsync();
        Assert.False(_client.IsUsingUdp);
        await Until("bye", () => udp.Count(CallumProtocol.TypeBye) == 1);
    }

    [Theory]
    [InlineData("callem.cloudfort.ir", true)]
    [InlineData("relay.example.com:8443", true)]
    [InlineData("localhost:1111", false)]
    [InlineData("10.0.2.2:1111", false)]
    [InlineData("[::1]:1111", false)]
    public void NamedHostsDefaultToTls(string server, bool tls)
        => Assert.Equal(tls, VoiceClient.DefaultsToTls(server));
}
