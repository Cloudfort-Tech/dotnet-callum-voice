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

    /// <summary>Use WSS (TLS) instead of WS. Auto-detected when <c>null</c>.</summary>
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
}
