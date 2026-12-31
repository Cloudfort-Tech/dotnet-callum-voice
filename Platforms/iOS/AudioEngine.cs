#if IOS || MACCATALYST
using System.Collections.Concurrent;
using AVFoundation;
using Foundation;
using UIKit;

namespace Callum.Voice;

/// <summary>
/// iOS / MacCatalyst audio engine using <c>AVAudioEngine</c>.
/// Captures from the input node (microphone) and plays back via <c>AVAudioPlayerNode</c>.
/// </summary>
public sealed class AudioEngine : IAudioEngine
{
    private const int PeerRingCapacity = 96_000;
    private const int PlaybackFrameCount = 960; // 20 ms at 48 kHz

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

        /// <summary>Read up to <paramref name="maxSamples"/> into <paramref name="dest"/>. Returns count read.</summary>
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
    private readonly ConcurrentDictionary<string, PeerRing> _peerRings = new();

    private AVAudioEngine? _engine;
    private AVAudioPlayerNode? _playerNode;
    private AVAudioFormat? _playbackFormat; // float32 mono at target sample rate
    private Thread? _playbackThread;
    private volatile bool _captureActive;
    private volatile bool _playbackRunning;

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
        var tcs = new TaskCompletionSource<bool>();
        AVAudioSession.SharedInstance().RequestRecordPermission(granted =>
            tcs.SetResult(granted));
        return tcs.Task;
    }

    // ── Engine setup ────────────────────────────────────────────

    private void EnsureEngine()
    {
        if (_engine is not null) return;

        // Configure audio session for voice chat
        var session = AVAudioSession.SharedInstance();
        session.SetCategory(AVAudioSessionCategory.PlayAndRecord,
            AVAudioSessionCategoryOptions.DefaultToSpeaker | AVAudioSessionCategoryOptions.AllowBluetooth);
        NSError? modeErr;
        session.SetMode(AVAudioSessionMode.VoiceChat, out modeErr);
        session.SetActive(true);

        _engine = new AVAudioEngine();

        // ── Player node (playback) ──
        _playerNode = new AVAudioPlayerNode();
        _engine.AttachNode(_playerNode);
        // Let the engine determine the format automatically.
        _engine.Connect(_playerNode, _engine.MainMixerNode, _playbackFormat);
        // Use the input node's format for buffer creation (GetBusOutputFormat works on iOS).
        _playbackFormat = _engine.InputNode.GetBusOutputFormat(0);

        // ── Input tap (capture) ──
        var inputNode = _engine.InputNode;
        var inputFormat = inputNode.GetBusOutputFormat(0);
        inputNode.InstallTapOnBus(0, 4096, inputFormat, OnCaptureTap);

        try
        {
            _engine.Prepare();
            _engine.StartAndReturnError(out var err);
            if (err is not null)
                ErrorOccurred?.Invoke($"AVAudioEngine start failed: {err.LocalizedDescription}");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"AVAudioEngine error: {ex.Message}");
        }
    }

    // ── Capture callback (input tap) ────────────────────────────

    private void OnCaptureTap(AVAudioPcmBuffer buffer, AVAudioTime when)
    {
        if (!_captureActive || buffer.FrameLength == 0) return;

        try
        {
            var fmt = buffer.Format;
            int frameCount = (int)buffer.FrameLength;

            // iOS input node typically delivers float32 data.
            IntPtr channelPtr = buffer.FloatChannelData;

            unsafe
            {
                var channelData = (float*)channelPtr;

                if ((int)fmt.SampleRate == _sampleRate)
                {
                    var samples = new short[frameCount];
                    for (int i = 0; i < frameCount; i++)
                    {
                        float v = channelData[i];
                        if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                        samples[i] = (short)(v * 32767f);
                    }
                    AudioCaptured?.Invoke(samples);
                }
                else
                {
                    // Simple linear resampling to target sample rate
                    double ratio = (double)fmt.SampleRate / _sampleRate;
                    int outLen = (int)(frameCount / ratio);
                    var samples = new short[outLen];
                    for (int i = 0; i < outLen; i++)
                    {
                        double srcIdx = i * ratio;
                        int lo = (int)srcIdx;
                        int hi = Math.Min(lo + 1, frameCount - 1);
                        double frac = srcIdx - lo;
                        float v = (float)(channelData[lo] * (1 - frac) + channelData[hi] * frac);
                        if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                        samples[i] = (short)(v * 32767f);
                    }
                    AudioCaptured?.Invoke(samples);
                }
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Capture tap error: {ex.Message}");
        }
    }

    // ── Playback thread (feeds AVAudioPlayerNode) ───────────────

    private void PlaybackThreadEntry()
    {
        try
        {
            // Jitter pre-buffer, in samples: PeerRing.Available counts samples, so the threshold
            // this replaces (8) opened the moment 8 samples existed — 0.17 ms of audio — and gave
            // the stream no jitter cover. Bounded so a quiet room still starts playback.
            int warmupSamples = PlaybackFrameCount * 4; // 80 ms
            DateTime warmupDeadline = DateTime.UtcNow.AddMilliseconds(400);
            while (_playbackRunning && warmupSamples > 0)
            {
                int totalAvailable = 0;
                foreach (var ring in _peerRings.Values)
                    totalAvailable += ring.Available;
                if (totalAvailable >= warmupSamples || DateTime.UtcNow >= warmupDeadline)
                    break;
                Thread.Sleep(10);
            }

            _playerNode?.Play();
            var mixBuffer = new short[PlaybackFrameCount];
            var peerBuffer = new short[PlaybackFrameCount];

            while (_playbackRunning)
            {
                // Mix all peer rings into mixBuffer
                Array.Clear(mixBuffer, 0, mixBuffer.Length);
                bool hasData = false;

                int peerCount = _peerRings.Count;
                // Scale each stream so N peers summed stay inside the sample range.
                float scale = peerCount > 1 ? Math.Min(1.0f, 0.8f / peerCount) : 1.0f;

                foreach (var ring in _peerRings.Values)
                {
                    // Read into a scratch buffer and add it in. Read() fills its destination
                    // from index 0, so taking every peer straight into mixBuffer left only the
                    // last one audible: a "mix" that dropped all the others.
                    int read = ring.Read(peerBuffer, PlaybackFrameCount);
                    if (read <= 0) continue;
                    hasData = true;
                    for (int i = 0; i < read; i++)
                    {
                        int mixed = mixBuffer[i] + (int)(peerBuffer[i] * scale);
                        mixBuffer[i] = (short)(mixed > short.MaxValue ? short.MaxValue
                                          : mixed < short.MinValue ? short.MinValue : mixed);
                    }
                }

                // Create PCM buffer in float32 format
                var pcmBuffer = new AVAudioPcmBuffer(_playbackFormat!, (uint)PlaybackFrameCount);
                pcmBuffer.FrameLength = (uint)PlaybackFrameCount;

                unsafe
                {
                    var dest = (float*)pcmBuffer.FloatChannelData;
                    for (int i = 0; i < PlaybackFrameCount; i++)
                    {
                        float sample = mixBuffer[i] / 32768f;
                        if (sample > 1f) sample = 1f;
                        else if (sample < -1f) sample = -1f;
                        dest[i] = sample;
                    }
                }

                _playerNode?.ScheduleBuffer(pcmBuffer, null, (AVAudioPlayerNodeBufferOptions)0, null);

                if (!hasData)
                    Thread.Sleep(10); // avoid busy-wait when idle
            }
        }
        catch (Exception ex)
        {
            if (_playbackRunning)
                ErrorOccurred?.Invoke($"Playback error: {ex.Message}");
        }
    }

    // ── Public API ──────────────────────────────────────────────

    public void StartCapture()
    {
        EnsureEngine();
        _captureActive = true;
    }

    public void StopCapture()
    {
        _captureActive = false;
    }

    public void StartPlayback()
    {
        EnsureEngine();
        if (_playbackRunning) return;
        _playbackRunning = true;
        _playbackThread = new Thread(PlaybackThreadEntry) { Name = "AVAudio-Playback", IsBackground = true };
        _playbackThread.Start();
    }

    public void StopPlayback()
    {
        _playbackRunning = false;
        _playbackThread?.Join(2000);
        _playbackThread = null;
        try { _playerNode?.Stop(); } catch { }
    }

    public void EnqueuePeerAudio(string peerId, short[] samples)
    {
        var ring = _peerRings.GetOrAdd(peerId, _ => new PeerRing());
        ring.Enqueue(samples);
    }

    public void RemovePeer(string peerId)
    {
        if (_peerRings.TryRemove(peerId, out var ring)) ring.Clear();
    }

    public void ClearPeers()
    {
        foreach (var r in _peerRings.Values) r.Clear();
        _peerRings.Clear();
    }

    public void SetPlaybackVolume(float volume)
    {
        _volume = Math.Clamp(volume, 0f, 2f);
        _playerNode ??= null; // no-op guard
        if (_playerNode is not null)
            _playerNode.Volume = _volume;
    }

    private float _volume = 1.0f;

    public void Dispose()
    {
        _captureActive = false;
        _playbackRunning = false;
        _playbackThread?.Join(2000);
        ReleaseScreenAwake();
        try
        {
            _engine?.InputNode.RemoveTapOnBus(0);
            _engine?.Stop();
            _engine?.Dispose();
        }
        catch { }
        _engine = null;
        _playerNode = null;
        ClearPeers();
    }

    // ── Power management ────────────────────────────────────────

    public void KeepScreenAwake()
    {
        try
        {
            UIApplication.SharedApplication.IdleTimerDisabled = true;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"KeepScreenAwake failed: {ex.Message}");
        }
    }

    public void ReleaseScreenAwake()
    {
        try
        {
            UIApplication.SharedApplication.IdleTimerDisabled = false;
        }
        catch { }
    }
}
#endif
