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

    /// <summary>
    /// Loudspeaker preference, applied when the track exists. Null means the host has not
    /// chosen: Android routes MODE_IN_COMMUNICATION to the earpiece, which reads as "no
    /// audio comes back" on a phone nobody is holding to their ear, so the default is the
    /// loudspeaker and the host can still ask for the earpiece.
    /// </summary>
    private bool? _speakerPreferred;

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

                // The output device is chosen on the track itself, so it can only be applied
                // once the track exists: a SetSpeakerphoneOn() issued before the room was
                // joined used to be dropped, and with no call made Android kept the earpiece.
                ApplyOutputRouting(am);
            }
        }
        catch { }

        _playbackThread = new Thread(PlaybackLoop) { Name = "AudioTrack-Playback", IsBackground = true };
        _playbackThread.Start();
    }

    private void PlaybackLoop()
    {
        var mixBuffer = new short[MixSamples];
        var peerBuffer = new short[MixSamples];
        // Jitter pre-buffer, in samples: PeerRing.Available counts samples, so the threshold
        // this replaces was written in frames and opened on a fraction of one frame.
        int warmupSamples = FrameSamples * JitterFrames; // 80 ms of audio before the first write

        try
        {
            while (_playbackRunning)
            {
                Array.Clear(mixBuffer, 0, mixBuffer.Length);
                bool hasData = false;

                // Accumulate enough audio before starting (jitter pre-buffer)
                if (warmupSamples > 0)
                {
                    int totalAvailable = 0;
                    foreach (var ring in _peerQueues.Values)
                        totalAvailable += ring.Available;
                    if (totalAvailable < warmupSamples)
                    {
                        // Write silence while waiting for jitter buffer to fill
                        _player!.Write(mixBuffer, 0, mixBuffer.Length);
                        Thread.Sleep(10);
                        continue;
                    }
                    warmupSamples = 0; // pre-buffer satisfied
                }

                int peerCount = _peerQueues.Count;
                if (peerCount > 0)
                {
                    // Scale each stream so N peers summed stay inside the sample range.
                    float scale = peerCount > 1 ? Math.Min(1.0f, 0.8f / peerCount) : 1.0f;

                    foreach (var ring in _peerQueues.Values)
                    {
                        // Read into a scratch buffer and add it in. Read() fills its
                        // destination from index 0, so taking every peer straight into
                        // mixBuffer left only the last one audible: a "mix" that dropped
                        // all the others rather than summing them.
                        int read = ring.Read(peerBuffer, MixSamples);
                        if (read <= 0) continue;
                        hasData = true;
                        for (int i = 0; i < read; i++)
                        {
                            int mixed = mixBuffer[i] + (int)(peerBuffer[i] * scale);
                            mixBuffer[i] = (short)(mixed > short.MaxValue ? short.MaxValue
                                              : mixed < short.MinValue ? short.MinValue : mixed);
                        }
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
        // Remembered even before a track exists: StartPlayback applies the stored choice, so
        // a host that picks the route while connecting does not have it silently dropped.
        _speakerPreferred = on;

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
            ApplyOutputRouting(am);

            Log($"Speakerphone {(on ? "ON (loudspeaker)" : "OFF (earpiece)")}");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"SetSpeakerphone failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Aim the live track at the loudspeaker or the earpiece. MODE_IN_COMMUNICATION routes to
    /// the earpiece unless the app says otherwise, which is why a call sounds dead on a phone
    /// lying on a table; the loudspeaker is therefore the default and the host can override it.
    /// </summary>
    void ApplyOutputRouting(AudioManager am)
    {
        bool speaker = _speakerPreferred ?? true;

        // SetPreferredDevice only exists from API 23 and only on a built track. The Java
        // setSpeakerphoneOn() is deliberately not used: it recreates the AudioTrack, which
        // drops this preference and the buffered audio with it.
        if (_player is null || Build.VERSION.SdkInt < BuildVersionCodes.M) return;

        AudioDeviceInfo? targetDevice = null;
        foreach (var dev in am.GetDevices(GetDevicesTargets.Outputs))
        {
            int type = (int)dev.Type;
            if (speaker && type == 2) { targetDevice = dev; break; }        // TYPE_BUILT_IN_SPEAKER
            if (!speaker && type == 1) { targetDevice = dev; break; }       // TYPE_BUILT_IN_EARPIECE
        }

        if (targetDevice is not null)
        {
            bool ok = _player.SetPreferredDevice(targetDevice);
            Log($"SetPreferredDevice type={(int)targetDevice.Type} result={ok}");
        }
        else
        {
            Log($"No output device found for type={(speaker ? 2 : 1)}");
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
