#if WINDOWS
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.System.Display;

namespace Callum.Voice;

/// <summary>
/// Windows audio engine using WASAPI (Windows Audio Session API) via COM interop.
/// Provides low-latency capture and playback for real-time voice chat.
/// </summary>
public sealed class AudioEngine : IAudioEngine
{
    // ── WASAPI Constants ────────────────────────────────────────
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const int WAVE_FORMAT_PCM = 1;
    private const int BufferDurationMs = 100;

    // ── CLSIDs / IIDs ───────────────────────────────────────────
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator   = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioClient         = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioRenderClient   = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IID_IAudioCaptureClient  = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    // ── Peer ring buffer ────────────────────────────────────────
    private sealed class PeerRing
    {
        private const int Capacity = 96_000; // ~2 s at 48 kHz
        private readonly short[] _buf = new short[Capacity];
        private int _write, _length;
        private readonly object _lock = new();

        public void Enqueue(short[] samples)
        {
            lock (_lock)
            {
                if (_length + samples.Length > Capacity)
                {
                    int drop = _length + samples.Length - Capacity;
                    _length -= drop;
                }
                for (int i = 0; i < samples.Length; i++)
                    _buf[(_write + i) % Capacity] = samples[i];
                _write = (_write + samples.Length) % Capacity;
                _length += samples.Length;
            }
        }

        public int Read(short[] dest, int maxSamples)
        {
            lock (_lock)
            {
                int count = Math.Min(_length, maxSamples);
                int start = (_write - _length + Capacity) % Capacity;
                for (int i = 0; i < count; i++)
                    dest[i] = _buf[(start + i) % Capacity];
                _length -= count;
                return count;
            }
        }

        public void Clear() { lock (_lock) { _write = 0; _length = 0; } }
    }

    // ── Fields ──────────────────────────────────────────────────
    private readonly int _sampleRate;
    private readonly ConcurrentDictionary<string, PeerRing> _peerQueues = new();

    private volatile bool _captureRunning;
    private volatile bool _playbackRunning;
    private Thread? _captureThread;
    private Thread? _playbackThread;

    // WASAPI COM objects (created on dedicated threads)
    private IMMDevice? _captureDevice;
    private IMMDevice? _renderDevice;
    private IAudioClient? _captureClient;
    private IAudioClient? _renderClient;
    private IAudioCaptureClient? _captureClientIf;
    private IAudioRenderClient? _renderClientIf;
    private IntPtr _captureEvent;
    private IntPtr _renderEvent;
    private int _captureBufferSize;
    private int _renderBufferSize;

    // Power management
    private DisplayRequest? _displayRequest;

    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;

    public AudioEngine(int sampleRate = 48_000)
    {
        _sampleRate = sampleRate;
    }

    public int SampleRate => _sampleRate;

    public Task<bool> RequestMicrophonePermission()
        => Task.FromResult(true); // Windows handles via OS settings

    // ── Capture ─────────────────────────────────────────────────

    public void StartCapture()
    {
        if (_captureRunning) return;
        _captureRunning = true;
        _captureThread = new Thread(CaptureThreadEntry) { Name = "WASAPI-Capture", IsBackground = true };
        _captureThread.SetApartmentState(ApartmentState.STA);
        _captureThread.Start();
    }

    public void StopCapture()
    {
        _captureRunning = false;
        if (_captureEvent != IntPtr.Zero) { SetEvent(_captureEvent); }
        _captureThread?.Join(2000);
        _captureThread = null;
    }

    private void CaptureThreadEntry()
    {
        try
        {
            CoInitializeEx(IntPtr.Zero, 2); // COINIT_APARTMENTTHREADED
            InitCapture();
            CaptureLoop();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Capture error: {ex.Message}");
        }
        finally
        {
            CleanupCapture();
            _captureRunning = false;
        }
    }

    private void InitCapture()
    {
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(
            Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;

        enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eCommunications, out var device);
        _captureDevice = (IMMDevice)device;

        var iid = IID_IAudioClient;
        _captureDevice.Activate(ref iid, (uint)CLSCTX.CLSCTX_INPROC_SERVER, IntPtr.Zero, out var ppAudioClient);
        _captureClient = (IAudioClient)Marshal.GetObjectForIUnknown(ppAudioClient);

        var format = CreateWaveFormat(_sampleRate);
        int hr = _captureClient.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultLinked,
            BufferDurationMs * 10_000, 0, ref format, Guid.Empty);

        if (hr < 0)
        {
            // Fallback to device mix format
            _captureClient.GetMixFormat(out var mixPtr);
            format = Marshal.PtrToStructure<WaveFormatEx>(mixPtr)!;
            format.nChannels = 1;
            format.wBitsPerSample = 16;
            format.nBlockAlign = (ushort)(format.nChannels * format.wBitsPerSample / 8);
            format.nAvgBytesPerSec = format.nSamplesPerSec * format.nBlockAlign;
            CoTaskMemFree(mixPtr);

            hr = _captureClient.Initialize(AudioClientShareMode.Shared,
                AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultLinked,
                BufferDurationMs * 10_000, 0, ref format, Guid.Empty);
            if (hr < 0) throw new COMException("IAudioClient.Initialize (capture)", hr);
        }

        _captureClient.GetBufferSize(out var bufFrames);
        _captureBufferSize = (int)bufFrames;

        _captureEvent = CreateEvent(IntPtr.Zero, false, false, null);
        _captureClient.SetEventHandle(_captureEvent);

        _captureClient.GetService(IID_IAudioCaptureClient, out var captureIf);
        _captureClientIf = (IAudioCaptureClient)captureIf;

        _captureClient.Start();
    }

    private void CaptureLoop()
    {
        var handles = new[] { _captureEvent };
        while (_captureRunning)
        {
            if (WaitForMultipleObjects(1, handles, false, 2000) != 0) continue;

            _captureClientIf!.GetNextPacketSize(out uint frames);
            while (frames > 0)
            {
                _captureClientIf.GetBuffer(out var dataPtr, out uint numFrames, out _, out _, out _);
                int frameCount = (int)numFrames;
                if (frameCount > 0)
                {
                    var samples = new short[frameCount];
                    Marshal.Copy(dataPtr, samples, 0, frameCount);
                    AudioCaptured?.Invoke(samples);
                }
                _captureClientIf.ReleaseBuffer(numFrames);
                _captureClientIf.GetNextPacketSize(out frames);
            }
        }
    }

    private void CleanupCapture()
    {
        try { _captureClient?.Stop(); } catch { }
        ReleaseCom(_captureClientIf);   _captureClientIf = null;
        ReleaseCom(_captureClient);     _captureClient = null;
        ReleaseCom(_captureDevice);     _captureDevice = null;
        if (_captureEvent != IntPtr.Zero) { CloseHandle(_captureEvent); _captureEvent = IntPtr.Zero; }
    }

    // ── Playback ────────────────────────────────────────────────

    public void StartPlayback()
    {
        if (_playbackRunning) return;
        _playbackRunning = true;
        _playbackThread = new Thread(PlaybackThreadEntry) { Name = "WASAPI-Playback", IsBackground = true };
        _playbackThread.SetApartmentState(ApartmentState.STA);
        _playbackThread.Start();
    }

    public void StopPlayback()
    {
        _playbackRunning = false;
        if (_renderEvent != IntPtr.Zero) { SetEvent(_renderEvent); }
        _playbackThread?.Join(2000);
        _playbackThread = null;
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
        // WASAPI volume is controlled at the OS level via the system mixer.
        // Store the gain for potential future software-boost use.
        _volume = Math.Clamp(volume, 0f, 2f);
    }

    private float _volume = 1.0f;

    private void PlaybackThreadEntry()
    {
        try
        {
            CoInitializeEx(IntPtr.Zero, 2);
            InitPlayback();
            PlaybackLoop();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Playback error: {ex.Message}");
        }
        finally
        {
            CleanupPlayback();
            _playbackRunning = false;
        }
    }

    private void InitPlayback()
    {
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(
            Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;

        enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eCommunications, out var device);
        _renderDevice = (IMMDevice)device;

        var iid = IID_IAudioClient;
        _renderDevice.Activate(ref iid, (uint)CLSCTX.CLSCTX_INPROC_SERVER, IntPtr.Zero, out var ppAudioClient);
        _renderClient = (IAudioClient)Marshal.GetObjectForIUnknown(ppAudioClient);

        var format = CreateWaveFormat(_sampleRate);
        int hr = _renderClient.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultLinked,
            BufferDurationMs * 10_000, 0, ref format, Guid.Empty);

        if (hr < 0)
        {
            _renderClient.GetMixFormat(out var mixPtr);
            format = Marshal.PtrToStructure<WaveFormatEx>(mixPtr)!;
            format.nChannels = 1;
            format.wBitsPerSample = 16;
            format.nBlockAlign = (ushort)(format.nChannels * format.wBitsPerSample / 8);
            format.nAvgBytesPerSec = format.nSamplesPerSec * format.nBlockAlign;
            CoTaskMemFree(mixPtr);

            hr = _renderClient.Initialize(AudioClientShareMode.Shared,
                AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultLinked,
                BufferDurationMs * 10_000, 0, ref format, Guid.Empty);
            if (hr < 0) throw new COMException("IAudioClient.Initialize (render)", hr);
        }

        _renderClient.GetBufferSize(out var bufFrames);
        _renderBufferSize = (int)bufFrames;

        _renderEvent = CreateEvent(IntPtr.Zero, false, false, null);
        _renderClient.SetEventHandle(_renderEvent);

        _renderClient.GetService(IID_IAudioRenderClient, out var renderIf);
        _renderClientIf = (IAudioRenderClient)renderIf;

        // Pre-fill buffer with silence
        _renderClientIf.GetBuffer((uint)_renderBufferSize, out var silentPtr);
        // Zero-fill is silence for PCM
        _renderClientIf.ReleaseBuffer((uint)_renderBufferSize, 0);

        _renderClient.Start();
    }

    private void PlaybackLoop()
    {
        var handles = new[] { _renderEvent };
        while (_playbackRunning)
        {
            if (WaitForMultipleObjects(1, handles, false, 2000) != 0) continue;

            _renderClient!.GetCurrentPadding(out uint padding);
            int available = _renderBufferSize - (int)padding;
            if (available <= 0) continue;

            _renderClientIf!.GetBuffer((uint)available, out var dataPtr);
            FillMixedAudio(dataPtr, available);
            _renderClientIf.ReleaseBuffer((uint)available, 0);
        }
    }

    private unsafe void FillMixedAudio(IntPtr dataPtr, int frameCount)
    {
        var dest = (short*)dataPtr;

        for (int i = 0; i < frameCount; i++) dest[i] = 0;

        int peerCount = _peerQueues.Count;
        if (peerCount == 0) return;

        float peerScale = peerCount > 1 ? Math.Min(1.0f, 0.8f / peerCount) : 1.0f;
        var temp = new short[frameCount];

        foreach (var ring in _peerQueues.Values)
        {
            int read = ring.Read(temp, frameCount);
            for (int i = 0; i < read; i++)
            {
                int mixed = dest[i] + temp[i];
                if (mixed > short.MaxValue) mixed = short.MaxValue;
                else if (mixed < short.MinValue) mixed = short.MinValue;
                dest[i] = (short)mixed;
            }
        }

        // Apply volume scaling to prevent clipping with multiple peers
        if (peerCount > 1)
        {
            for (int i = 0; i < frameCount; i++)
                dest[i] = (short)(dest[i] * peerScale);
        }
    }

    private void CleanupPlayback()
    {
        try { _renderClient?.Stop(); } catch { }
        ReleaseCom(_renderClientIf);   _renderClientIf = null;
        ReleaseCom(_renderClient);     _renderClient = null;
        ReleaseCom(_renderDevice);     _renderDevice = null;
        if (_renderEvent != IntPtr.Zero) { CloseHandle(_renderEvent); _renderEvent = IntPtr.Zero; }
    }

    // ── Helpers ─────────────────────────────────────────────────

    private static WaveFormatEx CreateWaveFormat(int sampleRate) => new()
    {
        wFormatTag = WAVE_FORMAT_PCM,
        nChannels = 1,
        nSamplesPerSec = (uint)sampleRate,
        wBitsPerSample = 16,
        nBlockAlign = 2,
        nAvgBytesPerSec = (uint)(sampleRate * 2),
        cbSize = 0,
    };

    private static void ReleaseCom(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            try { Marshal.ReleaseComObject(com); } catch { }
        }
    }

    public void Dispose()
    {
        StopCapture();
        StopPlayback();
        ReleaseScreenAwake();
        ClearPeers();
    }

    // ── Power management ────────────────────────────────────────

    public void KeepScreenAwake()
    {
        if (_displayRequest is not null) return;
        try
        {
            _displayRequest = new DisplayRequest();
            _displayRequest.RequestActive();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"KeepScreenAwake failed: {ex.Message}");
        }
    }

    public void ReleaseScreenAwake()
    {
        if (_displayRequest is null) return;
        try
        {
            _displayRequest.RequestRelease();
        }
        catch { }
        _displayRequest = null;
    }

    // ════════════════════════════════════════════════════════════
    // WASAPI COM Interop
    // ════════════════════════════════════════════════════════════

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
    private enum AudioClientShareMode { Shared = 0, Exclusive = 1 }

    [Flags]
    private enum AudioClientStreamFlags : uint
    {
        EventCallback = AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
        // Shared mode otherwise rejects a client format that differs from the
        // device mix format (usually float/stereo). AUTOCONVERTPCM + SRC_DEFAULT
        // make WASAPI resample the 16-bit mono stream we request instead of
        // returning AUDCLNT_E_UNSUPPORTED_FORMAT, which silently killed capture.
        SrcDefaultLinked = 0x10000000,
        AutoConvertPcm = 0x80000000,
    }

    private enum CLSCTX : uint { CLSCTX_INPROC_SERVER = 0x1 }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint   nSamplesPerSec;
        public uint   nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr ppDevices);
        void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, [MarshalAs(UnmanagedType.IUnknown)] out object ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, out IntPtr ppInterface);
        void OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        void GetState(out uint pdwState);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(AudioClientShareMode shareMode, AudioClientStreamFlags streamFlags,
                       long hnsBufferDuration, long hnsPeriodicity,
                       ref WaveFormatEx pFormat, Guid guidSession);
        void GetBufferSize(out uint bufferFrameCount);
        void GetStreamLatency(out long hnsLatency);
        [PreserveSig]
        int GetCurrentPadding(out uint numPaddingFrames);
        void IsFormatSupported(AudioClientShareMode shareMode, ref WaveFormatEx pFormat, out IntPtr ppClosestMatch);
        void GetMixFormat(out IntPtr ppFormat);
        void GetDevicePeriod(out long hnsDefaultPeriod, out long hnsMinimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr eventHandle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr ppData, out uint numFramesToRead, out uint flags,
                       out uint devicePosition, out uint qpcPosition);
        void ReleaseBuffer(uint numFramesWritten);
        void GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        void GetBuffer(uint numFramesRequested, out IntPtr ppData);
        void ReleaseBuffer(uint numFramesWritten, uint flags);
    }

    // ── P/Invoke ────────────────────────────────────────────────

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);
}
#endif
