namespace Callum.Voice;

/// <summary>
/// Platform-specific audio engine abstraction.
/// Each platform (Windows / Android / iOS / MacCatalyst) provides its own implementation.
/// </summary>
public interface IAudioEngine : IDisposable
{
    /// <summary>Actual sample rate the engine operates at (may differ from requested).</summary>
    int SampleRate { get; }

    /// <summary>Raised when raw PCM 16-bit mono samples are captured from the microphone.</summary>
    event Action<short[]>? AudioCaptured;

    /// <summary>Raised when an audio subsystem error occurs.</summary>
    event Action<string>? ErrorOccurred;

    // ── Microphone ──────────────────────────────────────────────

    /// <summary>Request OS microphone permission (no-op if already granted).</summary>
    Task<bool> RequestMicrophonePermission();

    /// <summary>Start capturing from the microphone.</summary>
    void StartCapture();

    /// <summary>Stop capturing from the microphone.</summary>
    void StopCapture();

    // ── Speaker / Playback ──────────────────────────────────────

    /// <summary>Start the playback engine (mixer ready to accept peer audio).</summary>
    void StartPlayback();

    /// <summary>Stop the playback engine.</summary>
    void StopPlayback();

    /// <summary>Enqueue PCM 16-bit mono samples from a remote peer for playback / mixing.</summary>
    void EnqueuePeerAudio(string peerId, short[] samples);

    /// <summary>Remove a peer's buffers (call when a peer leaves).</summary>
    void RemovePeer(string peerId);

    /// <summary>Clear all peer buffers without stopping playback.</summary>
    void ClearPeers();

    /// <summary>
    /// Set the playback volume.  <paramref name="volume"/> is 0.0 (silent) to 1.0 (full).
    /// Values above 1.0 are allowed on platforms that support software gain boost.
    /// </summary>
    void SetPlaybackVolume(float volume);

    // ── Power management ────────────────────────────────────────

    /// <summary>
    /// Prevent the screen from turning off and keep the CPU running
    /// so the voice connection stays alive even when the user locks the screen.
    /// Call this when the user joins a room / starts a call.
    /// </summary>
    void KeepScreenAwake();

    /// <summary>
    /// Start the platform foreground service (e.g. Android FGS with microphone type).
    /// Must be called AFTER microphone permission has been granted.
    /// No-op on platforms that don't require a foreground service.
    /// </summary>
    void StartCallForeground() { }

    /// <summary>
    /// Switch audio output between earpiece (<paramref name="on"/> = false)
    /// and loudspeaker (<paramref name="on"/> = true).
    /// No-op on platforms that don't support audio routing.
    /// </summary>
    void SetSpeakerphoneOn(bool on) { }

    /// <summary>
    /// Release the screen-awake / wake-lock acquired by <see cref="KeepScreenAwake"/>.
    /// Call this when the user leaves the room or disconnects.
    /// </summary>
    void ReleaseScreenAwake();
}
