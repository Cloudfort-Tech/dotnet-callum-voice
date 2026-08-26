#if ANDROID
using System.Collections.Concurrent;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Views;

namespace Callum.Voice;

/// <summary>
/// Android audio engine using <see cref="AudioRecord"/> (capture) and <see cref="AudioTrack"/> (playback).
/// </summary>
public sealed class AudioEngine : IAudioEngine
{
    private const int PeerRingCapacity = 96_000; // ~2 s at 48 kHz
    private const int FrameSamples = 960;        // 20 ms at 48 kHz
    private const int JitterFrames = 4;          // 80 ms jitter buffer
    private const int MixSamples = FrameSamples * JitterFrames; // 3840

    // ── Peer ring buffer ────────────────────────────────────────
    private sealed class PeerRing
    {
        private readonly short[] _buf = new short[PeerRingCapacity];
        private int _write, _length;
        private readonly object _lock = new();

        public void Enqueue(short[] samples)
        {
            lock (_lock)
            {
                if (_length + samples.Length > PeerRingCapacity)
                {
                    int drop = _length + samples.Length - PeerRingCapacity;
                    _length -= drop;
                }
                for (int i = 0; i < samples.Length; i++)
                    _buf[(_write + i) % PeerRingCapacity] = samples[i];
                _write = (_write + samples.Length) % PeerRingCapacity;
                _length += samples.Length;
            }
        }

        /// <summary>Read up to maxSamples into dest. Returns count read.</summary>
        public int Read(short[] dest, int maxSamples)
        {
            lock (_lock)
            {
                int count = Math.Min(_length, maxSamples);
                int start = (_write - _length + PeerRingCapacity) % PeerRingCapacity;
                for (int i = 0; i < count; i++)
                    dest[i] = _buf[(start + i) % PeerRingCapacity];
                _length -= count;
                return count;
            }
        }

        public int Available { get { lock (_lock) return _length; } }
        public void Clear() { lock (_lock) { _write = 0; _length = 0; } }
    }

    // ── Fields ──────────────────────────────────────────────────
    private readonly int _sampleRate;
    private readonly ConcurrentDictionary<string, PeerRing> _peerQueues = new();

    private AudioRecord? _recorder;
    private AudioTrack? _player;
    private Thread? _captureThread;
    private Thread? _playbackThread;
    private volatile bool _captureRunning;
    private volatile bool _playbackRunning;

    // Power management
    private PowerManager.WakeLock? _wakeLock;

    // Volume
    private float _volume = 1.0f;

    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;

    public AudioEngine(int sampleRate = 48_000)
    {
        _sampleRate = sampleRate;
    }

    public int SampleRate => _sampleRate;

    // ── Permissions ─────────────────────────────────────────────

    public Task<bool> RequestMicrophonePermission()
    {
        var ctx = Android.App.Application.Context;
        bool granted = Android.Content.PM.Permission.Granted ==
            AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.RecordAudio);

        if (!granted)
        {
            // Try to request via the current Activity if available
            if (ctx is Android.App.Activity activity)
            {
                activity.RequestPermissions([Android.Manifest.Permission.RecordAudio], 1001);
                // Re-check after a short delay (host apps should handle this properly)
                return Task.Run(async () =>
                {
                    await Task.Delay(3000);
                    return Android.Content.PM.Permission.Granted ==
                        AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.RecordAudio);
                });
            }
            // No activity context — host app must request permission before using the library
        }

        return Task.FromResult(granted);
    }

    // ── Capture ─────────────────────────────────────────────────

    public void StartCapture()
    {
        if (_captureRunning) return;

        int minBuf = AudioRecord.GetMinBufferSize(_sampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        if (minBuf <= 0) minBuf = 4096;

        _recorder = new AudioRecord(
            AudioSource.VoiceCommunication,
            _sampleRate,
            ChannelIn.Mono,
            Encoding.Pcm16bit,
            minBuf * 2);

        if (_recorder.State != Android.Media.State.Initialized)
        {
            ErrorOccurred?.Invoke("AudioRecord failed to initialize");
            return;
        }

        _recorder.StartRecording();
        _captureRunning = true;

        _captureThread = new Thread(CaptureLoop) { Name = "AudioRecord-Capture", IsBackground = true };
        _captureThread.Start();
    }

    private void CaptureLoop()
    {
        var buffer = new short[960]; // 20 ms at 48 kHz
        try
        {
            while (_captureRunning)
            {
                int read = _recorder!.Read(buffer, 0, buffer.Length);
                if (read > 0)
                {
                    var samples = new short[read];
                    Array.Copy(buffer, samples, read);
                    AudioCaptured?.Invoke(samples);
                }
                else if (read < 0)
                {
                    ErrorOccurred?.Invoke($"AudioRecord read error: {read}");
                    Thread.Sleep(10);
                }
            }
        }
        catch (Exception ex)
        {
            if (_captureRunning)
                ErrorOccurred?.Invoke($"Capture error: {ex.Message}");
        }
    }

    public void StopCapture()
    {
        _captureRunning = false;
        _captureThread?.Join(2000);
        _captureThread = null;

        try { _recorder?.Stop(); } catch { }
        _recorder?.Release();
        _recorder = null;
    }

    // ── Playback ────────────────────────────────────────────────

    public void StartPlayback()
    {
        if (_playbackRunning) return;

        int minBuf = AudioTrack.GetMinBufferSize(_sampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        if (minBuf <= 0) minBuf = 4096;

        // 8× minimum buffer absorbs scheduling jitter and prevents underruns
        int trackBuf = Math.Max(minBuf * 8, MixSamples * 4);

        var attrs = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.VoiceCommunication)
            .SetContentType(AudioContentType.Speech)
            .Build();

        var fmt = new AudioFormat.Builder()
            .SetSampleRate(_sampleRate)
            .SetEncoding(Encoding.Pcm16bit)
            .SetChannelMask(ChannelOut.Mono)
            .Build();

        _player = new AudioTrack.Builder()
            .SetAudioAttributes(attrs)
            .SetAudioFormat(fmt)
            .SetBufferSizeInBytes(trackBuf)
            .SetTransferMode(AudioTrackMode.Stream)
            .Build();

        if (_player.State != AudioTrackState.Initialized)
        {
            ErrorOccurred?.Invoke("AudioTrack failed to initialize");
            return;
        }

        _player.Play();
        _playbackRunning = true;

        // Set AudioTrack to full volume
        _player.SetVolume(1.0f);

        // Raise stream volume to ~80 % of max so output is clearly audible
        try
        {
            var ctx = Android.App.Application.Context;
            var am = ctx.GetSystemService(Context.AudioService) as AudioManager;
            if (am is not null)
            {
                // Set VoIP mode — allows speakerphone routing for third-party apps
                am.Mode = Mode.InCommunication;

                int max = am.GetStreamMaxVolume(Android.Media.Stream.VoiceCall);
                int target = (int)(max * 0.8f);
                if (target > 0) am.SetStreamVolume(Android.Media.Stream.VoiceCall, target, 0);
            }
        }
        catch { }

        _playbackThread = new Thread(PlaybackLoop) { Name = "AudioTrack-Playback", IsBackground = true };
        _playbackThread.Start();
    }

    private void PlaybackLoop()
    {
        var mixBuffer = new short[MixSamples];
        // Jitter pre-buffer: accumulate audio before first write
        int warmupFrames = JitterFrames * 4; // ~320 ms
        float peerScale = 1.0f;

        try
        {
            while (_playbackRunning)
            {
                Array.Clear(mixBuffer, 0, mixBuffer.Length);
                bool hasData = false;

                // Accumulate enough audio before starting (jitter pre-buffer)
                if (warmupFrames > 0)
                {
                    int totalAvailable = 0;
                    foreach (var ring in _peerQueues.Values)
                        totalAvailable += ring.Available;
                    if (totalAvailable < warmupFrames)
                    {
                        // Write silence while waiting for jitter buffer to fill
                        _player!.Write(mixBuffer, 0, mixBuffer.Length);
                        Thread.Sleep(10);
                        continue;
                    }
                    warmupFrames = 0; // pre-buffer satisfied
                }

                int peerCount = _peerQueues.Count;
                if (peerCount > 0)
                {
                    // Scale down when mixing multiple peers to prevent clipping
                    peerScale = Math.Min(1.0f, 0.8f / peerCount);

                    foreach (var ring in _peerQueues.Values)
                    {
                        int read = ring.Read(mixBuffer, MixSamples);
                        if (read > 0) hasData = true;
                    }

                    // Apply volume scaling to prevent clipping with multiple peers
                    if (peerCount > 1)
                    {
                        for (int i = 0; i < mixBuffer.Length; i++)
                            mixBuffer[i] = (short)(mixBuffer[i] * peerScale);
                    }
                }

                // Always write full buffer — silence keeps AudioTrack clock steady
                _player!.Write(mixBuffer, 0, mixBuffer.Length);

                if (!hasData) Thread.Sleep(10); // gentle yield when idle
            }
        }
        catch (Exception ex)
        {
            if (_playbackRunning)
                ErrorOccurred?.Invoke($"Playback error: {ex.Message}");
        }
    }

    public void StopPlayback()
    {
        _playbackRunning = false;
        _playbackThread?.Join(2000);
        _playbackThread = null;

        try { _player?.Stop(); } catch { }
        try { _player?.Flush(); } catch { }
        _player?.Release();
        _player = null;
    }

    public void EnqueuePeerAudio(string peerId, short[] samples)
    {
        var q = _peerQueues.GetOrAdd(peerId, _ => new PeerRing());
        q.Enqueue(samples);
    }

    public void RemovePeer(string peerId)
    {
        if (_peerQueues.TryRemove(peerId, out var q)) q.Clear();
    }

    public void ClearPeers()
    {
        foreach (var q in _peerQueues.Values) q.Clear();
        _peerQueues.Clear();
    }

    public void SetPlaybackVolume(float volume)
    {
        _volume = Math.Clamp(volume, 0f, 2f); // allow up to 2× software boost
        _player?.SetVolume(_volume);
    }

    public void SetSpeakerphoneOn(bool on)
    {
        try
        {
            var ctx = Android.App.Application.Context;
            var am = ctx.GetSystemService(Context.AudioService) as AudioManager;
            if (am is null) return;

            // VoIP mode — allows speakerphone routing for third-party apps
            am.Mode = Mode.InCommunication;

            // Use ONLY AudioTrack.SetPreferredDevice for routing.
            // Do NOT call Java setSpeakerphoneOn() — it destroys and recreates
            // the AudioTrack, losing the preferred device setting.
            if (_player is not null && Build.VERSION.SdkInt >= BuildVersionCodes.M)
            {
                var outputDevices = am.GetDevices(GetDevicesTargets.Outputs);
                AudioDeviceInfo? targetDevice = null;

                foreach (var dev in outputDevices)
                {
                    if (on && (int)dev.Type == 2) // TYPE_BUILT_IN_SPEAKER
                    {
                        targetDevice = dev;
                        break;
                    }
                    if (!on && (int)dev.Type == 1) // TYPE_BUILT_IN_EARPIECE
                    {
                        targetDevice = dev;
                        break;
                    }
                }

                if (targetDevice is not null)
                {
                    bool ok = _player.SetPreferredDevice(targetDevice);
                    Log($"SetPreferredDevice type={(int)targetDevice.Type} result={ok}");
                }
                else
                {
                    Log($"No device found for type={(on ? 2 : 1)}");
                }
            }

            Log($"Speakerphone {(on ? "ON (loudspeaker)" : "OFF (earpiece)")}");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"SetSpeakerphone failed: {ex.Message}");
        }
    }

    private void Log(string msg)
    {
        System.Diagnostics.Debug.WriteLine($"[AudioEngine] {msg}");
    }

    public void Dispose()
    {
        StopCapture();
        StopPlayback();
        ReleaseScreenAwake();
        ClearPeers();

        // Reset audio mode back to default
        try
        {
            var ctx = Android.App.Application.Context;
            var am = ctx.GetSystemService(Context.AudioService) as AudioManager;
            if (am is not null)
                am.Mode = Mode.Normal;
        }
        catch { }
    }

    // ── Power management ────────────────────────────────────────

    public void KeepScreenAwake()
    {
        try
        {
            var ctx = Android.App.Application.Context;

            // 1) Partial wake lock — keeps CPU running even when screen is off
            var pm = ctx.GetSystemService(Context.PowerService) as PowerManager;
            if (pm is null) return;
            _wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "Callum:Voice");
            _wakeLock.SetReferenceCounted(false);
            _wakeLock.Acquire();

            // 2) Keep screen on in the current activity window
            if (ctx is Android.App.Activity activity)
            {
                activity.RunOnUiThread(() =>
                {
                    activity.Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
                });
            }

            // 3) Foreground service is started separately via StartCallForeground()
            //    after RECORD_AUDIO permission is granted
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"KeepScreenAwake failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Start the foreground service for the voice call.
    /// Must be called AFTER RECORD_AUDIO permission is granted.
    /// </summary>
    public void StartCallForeground()
    {
        try
        {
            var ctx = Android.App.Application.Context;
            VoiceForegroundService.Start(ctx);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"StartCallForeground failed: {ex.Message}");
        }
    }

    public void ReleaseScreenAwake()
    {
        try
        {
            // Stop foreground service
            var ctx = Android.App.Application.Context;
            VoiceForegroundService.Stop(ctx);

            // Clear keep-screen-on flag
            if (ctx is Android.App.Activity activity)
            {
                activity.RunOnUiThread(() =>
                {
                    activity.Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
                });
            }

            // Release wake lock
            _wakeLock?.Release();
            _wakeLock = null;
        }
        catch { }
    }
}

// ── Native permission helper (no MAUI dependency) ──────────────
// Host apps should handle permission requests in their UI layer.
// The library checks grant status via ContextCompat.
#endif
