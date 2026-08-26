namespace Callum.Voice;

/// <summary>
/// Connection state of the <see cref="VoiceClient"/>.
/// </summary>
public enum VoiceClientState
{
    /// <summary>Not connected, not attempting to connect.</summary>
    Disconnected,

    /// <summary>Establishing WebSocket connection.</summary>
    Connecting,

    /// <summary>Connected to server, not yet in a room.</summary>
    Connected,

    /// <summary>Joined a room and ready for audio.</summary>
    InRoom,

    /// <summary>Attempting to reconnect after an unexpected disconnect.</summary>
    Reconnecting,
}
