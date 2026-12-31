# Callum.Voice — کتابخانه صوت بلادرنگ (Real-Time Voice Chat)

کتابخانه‌ی `.NET` برای ارتباط صوتی بلادرنگ چندسکویی از طریق سرور Go (`phonil-opus`).  
تمام منطق **ضبط میکروفن**، **پخش صدا**، **اتصال WebSocket**، **میکس صدای چند کاربر**، **تشخیص صحبت** و **مدیریت اتاق** در این کتابخانه پیاده‌سازی شده است.

---

## فهرست

- [معماری کتابخانه](#معماری-کتابخانه)
- [ساختار فایل‌ها](#ساختار-فایلها)
- [پروتکل ارتباط](#پروتکل-ارتباط)
- [پلتفرم‌های پشتیبانی‌شده](#پلتفرمهای-پشتیبانی‌شده)
  - [.NET MAUI (Android / iOS / Windows)](#1-net-maui)
  - [WPF (Windows)](#2-wpf-windows)
  - [ASP.NET Core MVC (Server-Side)](#3-aspnet-core-mvc)
  - [Blazor WebAssembly](#4-blazor-webassembly)
  - [Avalonia UI](#5-avalonia-ui)
  - [Console App (.NET)](#6-console-app)
  - [Unity](#7-unity)
- [API Reference](#api-reference)
- [VoiceConfig](#voiceconfig)
- [Events](#events)
- [نکات مهم](#نکات-مهم)

---

## معماری کتابخانه

```
┌──────────────────────────────────────────────────────────┐
│                    Callum.Voice                         │
│                                                          │
│  ┌─────────────┐     ┌──────────────┐     ┌──────────┐ │
│  │ VoiceClient  │────▶│ IAudioEngine │────▶│ Platform │ │
│  │              │◀────│  (interface) │◀────│  Audio   │ │
│  │ • WebSocket  │     │              │     │  Engine  │ │
│  │ • Room Mgmt │     │ • Capture    │     │          │ │
│  │ • Peer Track│     │ • Playback   │     │ • WASAPI │ │
│  │ • Speaking  │     │ • Volume     │     │ • AVAudio│ │
│  │ • Reconnect │     │ • Power Mgmt │     │ • AudioR.│ │
│  └─────────────┘     └──────────────┘     └──────────┘ │
│         │                                      ▲         │
│         │ WebSocket (PCM 16-bit mono)          │         │
│         ▼                                      │         │
│  ┌─────────────┐                              │         │
│  │  Go Server   │────── PCM Audio ────────────┘         │
│  │ (phonil-opus)│                                        │
│  └─────────────┘                                        │
└──────────────────────────────────────────────────────────┘
```

### لایه‌ها

| لایه | مسئولیت |
|------|---------|
| **VoiceClient** | منطق شبکه (WebSocket)، مدیریت اتاق، ردیابی کاربران، تشخیص صحبت، اتصال مجدد خودکار |
| **IAudioEngine** | رابط (interface) برای ضبط و پخش صدا — هر پلتفرم پیاده‌سازی خاص خود را دارد |
| **AudioEngine (Platform)** | پیاده‌سازی اختصاصی هر پلتفرم: Android (AudioRecord/AudioTrack)، iOS (AVAudioEngine)، Windows (WASAPI) |

---

## ساختار فایل‌ها

```
Callum.Voice/
├── VoiceClient.cs              # منطق اصلی: WebSocket، اتاق، میکس، تشخیص صحبت
├── VoiceConfig.cs              # تنظیمات اتصال (سرور، API Key، نرخ نمونه‌برداری)
├── VoiceClientState.cs         # وضعیت‌های اتصال (Disconnected → Connected → InRoom)
├── IAudioEngine.cs             # رابط انتزاعی موتور صدا
├── Platforms/
│   ├── Android/
│   │   ├── AudioEngine.cs      # ضبط/پخش با AudioRecord/AudioTrack + Ring Buffer
│   │   └── VoiceForegroundService.cs  # سرویس پس‌زمینه Android
│   ├── iOS/
│   │   └── AudioEngine.cs      # ضبط/پخش با AVAudioEngine + AVAudioPlayerNode
│   ├── MacCatalyst/
│   │   └── (از همان iOS engine استفاده می‌شود)
│   └── Windows/
│       └── AudioEngine.cs      # ضبط/پخش با WASAPI (COM Interop)
└── Callum.Voice.csproj
```

---

## پروتکل ارتباط

### WebSocket Connection

```
ws(s)://{server}/ws?room=__lobby__&peer={peerId}&api_key={apiKey}
```

### پیام متنی (JSON) — ورود به اتاق

```json
{
  "type": "join",
  "room": "room-id",
  "peer": "user-123",
  "sampleRate": 48000
}
```

### پیام باینری (صدا) — فرمت بسته

```
[1B RoomLen][RoomID][1B PeerLen][PeerID][PCM Audio Data]
```

- **PCM Format**: 16-bit signed integer, mono, 48 kHz
- هر بسته شامل شناسه اتاق، شناسه فرستنده و داده‌ی صوتی خام است

---

## حالت انتقال: UDP یا WebSocket/TCP

یک متغیر تعیین می‌کند صدای پروتکل v2 روی کدام carrier برود. این متغیر چیزی را که روی سیم
است تغییر نمی‌دهد: قاب `0xCF` در هر دو carrier بایت‌به‌بایت یکسان است، و همین است که باعث
می‌شود یک peer روی UDP و یک peer روی WebSocket در یک اتاق با هم صحبت کنند. فقط socket عوض
می‌شود.

| `TransportMode` | socket یو‌دی‌پی | صدا تا وقتی UDP بالا نیامده | نبودِ UDP چگونه گزارش می‌شود |
|---|---|---|---|
| `Auto` (پیش‌فرض) | با دریافت `udp_token` از رله باز می‌شود | به WebSocket می‌افتد | رویداد `TransportDegraded` |
| `WebSocket` | هرگز باز نمی‌شود، حتی اگر token صادر شود | روی WebSocket می‌رود | — |
| `Udp` | الزامی است | **فرستاده نمی‌شود**: قاب‌ها رد می‌شوند و بی‌صدا به TCP تبدیل نمی‌شود | شمارندهٔ `FramesRefused` + رویداد degraded که نام حالت را می‌گوید |

سه راه برای تغییر، یک رفتار:

```csharp
// ۱. متغیر
var config = new VoiceConfig
{
    Server = "callem.cloudfort.ir",
    ApiKey = "vc_live_YOUR_API_KEY",
    PeerId = "player-1",
    TransportMode = TransportMode.Udp,
    UdpHostOverride = "194.62.43.188", // خالی = همان host که رله اعلام می‌کند
    UdpPortOverride = 1111,            // صفر = همان port اعلامی
};
var client = new VoiceClient(config, audioEngine);

// ۲. شی‌سازی متفاوت
var callum = new CallumClient("vc_live_YOUR_API_KEY", transportMode: TransportMode.Udp);

// ۳. زمان اجرا — از join بعدی اعمال می‌شود و هرگز session زنده را نمی‌شکند
callum.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);
```

دلیل وجود override: در بعضی نصب‌ها control plane (WebSocket) پشت دامنه و reverse proxy
است، ولی UDP فقط روی آدرس عمومی ماشین جواب می‌دهد. رله در آن حالت hostی را اعلام می‌کند که
دیتاگرام به آن نمی‌رسد و `Auto` بی‌صدا به TCP برمی‌گردد؛ override آدرس واقعی را پین می‌کند
(در این نصب `194.62.43.188:1111`). جایی که اصلاً مسیر UDP وجود ندارد،
`TransportMode.WebSocket` انتخاب صادقانه است، نه یک fallback.

`Transport` می‌گوید کدام carrier برنده شده، و در حالت `Udp` مقدار `FramesRefused` پاسخ این
سوال است که «چرا اتاق چیزی نمی‌شنود» — عدد غیرصفر یعنی plane بالا نیامده، نه اینکه mic
خاموش باشد. در یونیتی همین سه فیلد به‌صورت یک dropdown و دو فیلد override روی
`CallemBehaviour` در Inspector در دسترس‌اند.

---

## پلتفرم‌های پشتیبانی‌شده

### ۱. .NET MAUI

**وضعیت: پشتیبانی کامل — آماده تولید**

کتابخانه به صورت **NuGet package مستقل** (`Callum.Voice`) توزیع می‌شود و هیچ وابستگی به MAUI ندارد. فقط از native platform APIها استفاده می‌کند.

**Target Frameworks:**
```xml
<TargetFrameworks>net10.0-android;net10.0-ios;net10.0-maccatalyst;net10.0-windows10.0.19041.0</TargetFrameworks>
```

**Dependencies:**
- Android: `Xamarin.AndroidX.Core` (برای `ContextCompat` و `NotificationCompat`)
- iOS/MacCatalyst/Windows: بدون وابستگی اضافی

**حداقل نسخه‌های پشتیبانی‌شده:**
| پلتفرم | حداقل نسخه |
|---------|------------|
| Android | API 23 (6.0) |
| iOS | 15.0 |
| MacCatalyst | 15.0 |
| Windows | 10.0.17763.0 |

#### نصب از NuGet

```bash
dotnet add package Callum.Voice
```

#### مثال MAUI — صفحه اصلی

```csharp
using Callum.Voice;

public partial class VoicePage : ContentPage
{
    private VoiceClient? _client;

    public VoicePage()
    {
        InitializeComponent();
    }

    protected async override void OnAppearing()
    {
        base.OnAppearing();

        // 1. ساخت موتور صدا (پیاده‌سازی خودکار بر اساس پلتفرم)
        var audio = new AudioEngine(sampleRate: 48_000);

        // 2. ساخت کلاینت
        var config = new VoiceConfig
        {
            Server = "callem.cloudfort.ir",
            ApiKey = "vc_live_YOUR_API_KEY",
            PeerId = $"user-{Guid.NewGuid():N}",
            AutoReconnect = true,
        };

        _client = new VoiceClient(config, audio);

        // 3. ثبت رویدادها
        _client.Connected += () =>
            MainThread.BeginInvokeOnMainThread(() =>
                lblStatus.Text = "Connected");

        _client.PeerJoined += peerId =>
            MainThread.BeginInvokeOnMainThread(() =>
                lblPeers.Text += $"\n{peerId}");

        _client.PeerSpeaking += peerId =>
            MainThread.BeginInvokeOnMainThread(() =>
                lblSpeaking.Text = $"{peerId} is speaking...");

        _client.Error += ex =>
            MainThread.BeginInvokeOnMainThread(() =>
                lblStatus.Text = $"Error: {ex.Message}");

        // 4. اتصال و ورود به اتاق
        await _client.ConnectAsync();
        await _client.JoinRoomAsync("general");

        // 5. فعال‌سازی میکروفن
        await _client.EnableMicAsync();
    }

    private async void OnToggleMic(object sender, EventArgs e)
    {
        bool isOn = await _client!.ToggleMicAsync();
        btnMic.Text = isOn ? "🎤 Mute" : "🎤 Unmute";
    }

    protected override void OnDisappearing()
    {
        _client?.Dispose();
        base.OnDisappearing();
    }
}
```

---

### ۲. WPF (Windows)

**وضعیت: پشتیبانی کامل — بدون نیاز به تغییر**

کتابخانه هیچ وابستگی به MAUI ندارد و مستقیماً در پروژه WPF قابل استفاده است.

#### مثال WPF

```csharp
using System.Windows;
using Callum.Voice;

namespace MyWpfApp;

public partial class MainWindow : Window
{
    private VoiceClient? _client;

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void BtnConnect_Click(object sender, RoutedEventArgs e)
    {
        var audio = new AudioEngine(sampleRate: 48_000);

        var config = new VoiceConfig
        {
            Server = "callem.cloudfort.ir",
            ApiKey = "vc_live_YOUR_API_KEY",
            PeerId = $"wpf-user-{Guid.NewGuid():N}",
        };

        _client = new VoiceClient(config, audio);

        _client.Connected += () =>
            Dispatcher.Invoke(() => txtStatus.Text = "Connected");

        _client.PeerSpeaking += peerId =>
            Dispatcher.Invoke(() => txtSpeaking.Text = $"{peerId} speaking");

        await _client.ConnectAsync();
        await _client.JoinRoomAsync("general");
        await _client.EnableMicAsync();
    }

    private async void BtnToggleMic_Click(object sender, RoutedEventArgs e)
    {
        bool isOn = await _client!.ToggleMicAsync();
        btnMic.Content = isOn ? "Mute" : "Unmute";
    }

    protected override void OnClosed(EventArgs e)
    {
        _client?.Dispose();
        base.OnClosed(e);
    }
}
```

> **نکته:** `AudioEngine` ویندوز از WASAPI COM Interop استفاده می‌کند و کاملاً مستقل است.

#### پیاده‌سازی IAudioEngine سفارشی برای WPF

```csharp
using Callum.Voice;
using NAudio.Wave; // NuGet: NAudio

public class WpfAudioEngine : IAudioEngine
{
    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    // ... پیاده‌سازی با NAudio

    public int SampleRate => 48_000;
    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;

    public void StartCapture()
    {
        _waveIn = new WaveInEvent { WaveFormat = new WaveFormat(48000, 16, 1) };
        _waveIn.DataAvailable += (s, e) =>
        {
            var samples = new short[e.BytesRecorded / 2];
            Buffer.BlockCopy(e.Buffer, 0, samples, 0, e.BytesRecorded);
            AudioCaptured?.Invoke(samples);
        };
        _waveIn.StartRecording();
    }

    public void StopCapture() => _waveIn?.StopRecording();
    public void StartPlayback() { /* ... */ }
    public void StopPlayback() { /* ... */ }
    public void EnqueuePeerAudio(string peerId, short[] samples) { /* ... */ }
    public void RemovePeer(string peerId) { /* ... */ }
    public void ClearPeers() { /* ... */ }
    public void SetPlaybackVolume(float volume) { /* ... */ }
    public void KeepScreenAwake() { /* no-op on WPF */ }
    public void ReleaseScreenAwake() { /* no-op on WPF */ }
    public Task<bool> RequestMicrophonePermission() => Task.FromResult(true);
    public void Dispose() { StopCapture(); StopPlayback(); }
}
```

---

### ۳. ASP.NET Core MVC

**وضعیت: فقط سمت سرور — بدون ضبط/پخش صدا**

ASP.NET Core یک فریمورک **سمت سرور** است و دسترسی مستقیم به میکروفن/اسپیکر ندارد. اما می‌تواند:

- **سرور واسط** برای مسیریابی صدا باشد
- **SDK جاوااسکریپت** (`voice-chat-sdk.js`) را به مرورگر ارائه دهد
- از `VoiceClient` برای **اتصال سرور به اتاق** (مثلاً برای ضبط یا نظارت) استفاده کند

#### مثال ASP.NET Core — ارائه SDK به مرورگر

```csharp
// Controllers/VoiceController.cs
using Microsoft.AspNetCore.Mvc;

namespace MyWebApp.Controllers;

public class VoiceController : Controller
{
    public IActionResult Chat()
    {
        // صفحه HTML با SDK جاوااسکریپت
        return View();
    }
}
```

```html
<!-- Views/Voice/Chat.cshtml -->
<!DOCTYPE html>
<html>
<head>
    <title>Voice Chat</title>
    <!-- SDK را از سرور خودتان سرو کنید (از CDN بارگذاری نکنید) -->
    <script src="~/js/voice-chat-sdk.js"></script>
</head>
<body>
    <h1>Voice Chat Room</h1>
    <button onclick="join()">Join</button>
    <button onclick="toggleMic()">Toggle Mic</button>

    <script>
        const client = new VoiceChatSDK({
            server: 'callem.cloudfort.ir',
            apiKey: 'vc_live_YOUR_API_KEY',
            peerId: 'web-user-@ViewBag.UserId',
        });

        client.on('connected', () => client.joinRoom('general'));
        client.on('peer-speaking', (id) => console.log(`${id} speaking`));
        client.connect();

        async function join() {
            await client.joinRoom('general');
            await client.enableMic();
        }
        async function toggleMic() { await client.toggleMic(); }
    </script>
</body>
</html>
```

#### مثال ASP.NET Core — استفاده از VoiceClient سمت سرور (نظارت/ضبط)

```csharp
// Services/VoiceMonitor.cs
using Callum.Voice;

public class VoiceMonitorService : BackgroundService
{
    private VoiceClient? _client;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // سرور بدون میکروفن — فقط برای شنود/نظارت
        var audio = new HeadlessAudioEngine(); // پیاده‌سازی بدون صدا
        var config = new VoiceConfig
        {
            Server = "callem.cloudfort.ir",
            ApiKey = "vc_live_YOUR_API_KEY",
            PeerId = "server-monitor-01",
        };

        _client = new VoiceClient(config, audio);
        _client.PeerSpeaking += peerId =>
            Console.WriteLine($"[Monitor] {peerId} is speaking");

        await _client.ConnectAsync(ct);
        await _client.JoinRoomAsync("general");
    }
}

// پیاده‌سازی HeadlessAudioEngine (بدون سخت‌افزار صدا)
public class HeadlessAudioEngine : IAudioEngine
{
    public int SampleRate => 48_000;
    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;
    public Task<bool> RequestMicrophonePermission() => Task.FromResult(true);
    public void StartCapture() { }
    public void StopCapture() { }
    public void StartPlayback() { }
    public void StopPlayback() { }
    public void EnqueuePeerAudio(string peerId, short[] samples)
    {
        // صدا را دریافت کنید ولی پخش نکنید (فقط برای نظارت)
    }
    public void RemovePeer(string peerId) { }
    public void ClearPeers() { }
    public void SetPlaybackVolume(float volume) { }
    public void KeepScreenAwake() { }
    public void ReleaseScreenAwake() { }
    public void Dispose() { }
}
```

---

### ۴. Blazor WebAssembly

**وضعیت: قابل استفاده — با Web Audio API از طریق JS Interop**

Blazor WASM در مرورگر اجرا می‌شود، بنابراین باید از `voice-chat-sdk.js` (SDK جاوااسکریپت) از طریق `IJSRuntime` استفاده کند.

#### مثال Blazor WASM

```razor
@page "/voice"
@inject IJSRuntime JS
@implements IAsyncDisposable

<h3>Voice Chat</h3>
<p>Status: @_status</p>
<p>Speaking: @_speaking</p>

<button @onclick="JoinRoom">Join</button>
<button @onclick="ToggleMic">Toggle Mic</button>

@code {
    private string _status = "Disconnected";
    private string _speaking = "";
    private IJSObjectReference? _jsModule;

    protected async override Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _jsModule = await JS.InvokeAsync<IJSObjectReference>(
                "import", "./js/voice-interop.js");
        }
    }

    public async Task JoinRoom()
    {
        if (_jsModule is not null)
            await _jsModule.InvokeVoidAsync("joinVoiceRoom", "general");
    }

    public async Task ToggleMic()
    {
        if (_jsModule is not null)
            await _jsModule.InvokeVoidAsync("toggleMic");
    }

    public async ValueTask DisposeAsync()
    {
        if (_jsModule is not null)
            await _jsModule.DisposeAsync();
    }
}
```

```javascript
// wwwroot/js/voice-interop.js
import VoiceChatSDK from './voice-chat-sdk.js';

const client = new VoiceChatSDK({
    server: 'callem.cloudfort.ir',
    apiKey: 'vc_live_YOUR_API_KEY',
    peerId: 'blazor-user-' + Date.now(),
});

client.on('connected', () => {
    DotNet.invokeMethodAsync('MyBlazorApp', 'OnVoiceStatus', 'Connected');
});

client.on('peer-speaking', (id) => {
    DotNet.invokeMethodAsync('MyBlazorApp', 'OnPeerSpeaking', id);
});

client.connect();

export function joinVoiceRoom(roomId) {
    client.joinRoom(roomId).then(() => client.enableMic());
}

export function toggleMic() {
    client.toggleMic();
}
```

---

### ۵. Avalonia UI

**وضعیت: قابل استفاده — مشابه WPF**

Avalonia یک فریمورک cross-platform UI است. برای استفاده از `Callum.Voice`:

- **Windows**: از `AudioEngine` ویندوز (WASAPI) استفاده کنید
- **Linux/macOS**: باید `IAudioEngine` سفارشی با PulseAudio/CoreAudio پیاده‌سازی کنید

#### مثال Avalonia

```csharp
// MainWindowViewModel.cs
using Callum.Voice;

public class MainWindowViewModel : ViewModelBase
{
    private VoiceClient? _client;
    private string _status = "Disconnected";

    public string Status
    {
        get => _status;
        set => this.RaiseAndSetIfChanged(ref _status, value);
    }

    public async Task ConnectAsync()
    {
        var audio = new AudioEngine(sampleRate: 48_000); // Windows WASAPI
        var config = new VoiceConfig
        {
            Server = "callem.cloudfort.ir",
            ApiKey = "vc_live_YOUR_API_KEY",
            PeerId = $"avalonia-{Guid.NewGuid():N}",
        };

        _client = new VoiceClient(config, audio);
        _client.Connected += () => Status = "Connected";
        _client.PeerSpeaking += id => Status = $"{id} speaking";

        await _client.ConnectAsync();
        await _client.JoinRoomAsync("general");
        await _client.EnableMicAsync();
    }
}
```

---

### ۶. Console App (.NET)

**وضعیت: قابل استفاده — Headless (بدون پخش/ضبط)**

برای ابزارهای خط فرمان، بات‌ها، یا سرویس‌های پس‌زمینه:

#### مثال Console — ربات نظارت

```csharp
using Callum.Voice;

var audio = new HeadlessAudioEngine();
var config = new VoiceConfig
{
    Server = "callem.cloudfort.ir",
    ApiKey = "vc_live_YOUR_API_KEY",
    PeerId = $"bot-{Guid.NewGuid():N}",
};

using var client = new VoiceClient(config, audio);

client.Connected += () => Console.WriteLine("[+] Connected");
client.PeerJoined += id => Console.WriteLine($"[+] Peer joined: {id}");
client.PeerSpeaking += id => Console.WriteLine($"[!] {id} is speaking");
client.PeerLeft += id => Console.WriteLine($"[-] Peer left: {id}");
client.Disconnected += () => Console.WriteLine("[-] Disconnected");

await client.ConnectAsync();
await client.JoinRoomAsync("general");

Console.WriteLine("Monitoring room... Press Enter to exit.");
Console.ReadLine();
```

---

### ۷. Unity

**وضعیت: پشتیبانی می‌شود — نیاز به پیاده‌سازی `IAudioEngine` سفارشی**

این کتابخانه شامل بیلد `netstandard2.1` است که در Unity (نسخه ۲۰۲۱.۲ به بالا) قابل استفاده است. از آنجا که Unity سیستم صوتی خود را دارد، باید `IAudioEngine` را با استفاده از APIهای یونیتی (`Microphone`، `AudioClip`، `OnAudioFilterRead`) پیاده‌سازی کنید.

#### راه‌اندازی

1. بسته NuGet را از طریق [NuGetForUnity](https://github.com/GlitchEnzo/NuGetForUnity) نصب کنید یا DLLها را دستی کپی کنید:
   ```bash
   dotnet add package Callum.Voice
   ```
2. کلاس `UnityAudioEngine` را بسازید (مثال زیر)
3. از `VoiceClient` مانند سایر پلتفرم‌ها استفاده کنید

#### مثال Unity — UnityAudioEngine

```csharp
using Callum.Voice;
using System.Collections.Concurrent;
using UnityEngine;

public class UnityAudioEngine : IAudioEngine
{
    private AudioClip? _micClip;
    private int _sampleRate = 48000;
    private float _volume = 1f;

    // Peer playback
    private readonly ConcurrentDictionary<string, ConcurrentQueue<short>> _peerBuffers = new();

    public int SampleRate => _sampleRate;
    public event Action<short[]>? AudioCaptured;
    public event Action<string>? ErrorOccurred;

    public Task<bool> RequestMicrophonePermission()
    {
        return Task.FromResult(true);
    }

    public void StartCapture()
    {
        _sampleRate = AudioSettings.outputSampleRate;
        var mic = Microphone.devices.Length > 0 ? Microphone.devices[0] : null;
        _micClip = Microphone.Start(mic, true, 1, _sampleRate);
    }

    public void StopCapture()
    {
        if (_micClip != null)
        {
            Microphone.End(null);
            _micClip = null;
        }
    }

    public void StartPlayback() { }
    public void StopPlayback() => _peerBuffers.Clear();

    public void EnqueuePeerAudio(string peerId, short[] samples)
    {
        var queue = _peerBuffers.GetOrAdd(peerId, _ => new ConcurrentQueue<short>());
        foreach (var s in samples) queue.Enqueue(s);
    }

    public void RemovePeer(string peerId) => _peerBuffers.TryRemove(peerId, out _);
    public void ClearPeers() => _peerBuffers.Clear();
    public void SetPlaybackVolume(float volume) => _volume = volume;
    public void KeepScreenAwake() => Screen.sleepTimeout = SleepTimeout.NeverSleep;
    public void ReleaseScreenAwake() => Screen.sleepTimeout = SleepTimeout.SystemSetting;

    /// <summary>
    /// توسط یونیتی روی ترِد صوتی فراخوانی می‌شود.
    /// داده‌های میکروفن را خوانده و صدای peerها را میکس می‌کند.
    /// </summary>
    public void OnAudioFilterRead(float[] data, int channels)
    {
        // 1) Capture mic samples
        if (_micClip != null)
        {
            var pos = Microphone.GetPosition(null);
            if (pos > 0)
            {
                var micData = new float[pos];
                _micClip.GetData(micData, 0);
                var pcm = new short[micData.Length];
                for (int i = 0; i < micData.Length; i++)
                    pcm[i] = (short)(Mathf.Clamp(micData[i], -1f, 1f) * 32767f);
                AudioCaptured?.Invoke(pcm);
            }
        }

        // 2) Mix peer audio into output
        for (int i = 0; i < data.Length; i++) data[i] = 0f;

        foreach (var kvp in _peerBuffers)
        {
            for (int i = 0; i < data.Length; i += channels)
            {
                if (kvp.Value.TryDequeue(out short sample))
                {
                    float f = (sample / 32768f) * _volume;
                    for (int c = 0; c < channels; c++)
                        data[i + c] += f;
                }
            }
        }
    }

    public void Dispose()
    {
        StopCapture();
        StopPlayback();
    }
}
```

#### مثال Unity — استفاده در MonoBehaviour

```csharp
using Callum.Voice;
using UnityEngine;

public class VoiceChatManager : MonoBehaviour
{
    private VoiceClient? _client;
    private UnityAudioEngine? _audio;

    async void Start()
    {
        _audio = new UnityAudioEngine();

        var config = new VoiceConfig
        {
            Server = "callem.cloudfort.ir",
            ApiKey = "vc_live_YOUR_API_KEY",
            PeerId = $"unity-{System.Guid.NewGuid():N}",
            AutoReconnect = true,
        };

        _client = new VoiceClient(config, _audio);
        _client.Connected += () => Debug.Log("[Voice] Connected");
        _client.PeerJoined += id => Debug.Log($"[Voice] Peer joined: {id}");
        _client.PeerSpeaking += id => Debug.Log($"[Voice] {id} speaking");
        _client.Error += ex => Debug.LogError($"[Voice] Error: {ex.Message}");

        await _client.ConnectAsync();
        await _client.JoinRoomAsync("general");
        await _client.EnableMicAsync();
    }

    void OnAudioFilterRead(float[] data, int channels)
    {
        _audio?.OnAudioFilterRead(data, channels);
    }

    void OnDestroy()
    {
        _client?.Dispose();
    }
}
```

> **نکته:** `VoiceChatManager` را به یک GameObject در صحنه متصل کنید. متد `OnAudioFilterRead` توسط یونیتی برای پردازش صدا روی ترِد صوتی فراخوانی می‌شود — باید روی یک MonoBehaviour باشد.

---

## API Reference

### VoiceClient

| Method | Return Type | توضیحات |
|--------|-------------|---------|
| `ConnectAsync(ct)` | `Task` | اتصال به سرور |
| `Disconnect()` | `void` | قطع اتصال |
| `JoinRoomAsync(roomId)` | `Task` | ورود به اتاق |
| `LeaveRoomAsync()` | `Task` | خروج از اتاق |
| `EnableMicAsync()` | `Task` | فعال‌سازی میکروفن (با درخواست مجوز) |
| `DisableMic()` | `void` | غیرفعال‌سازی میکروفن |
| `ToggleMicAsync()` | `Task<bool>` | تغییر وضعیت میکروفن |
| `EnableSpeaker()` | `void` | فعال‌سازی بلندگو (Android) |
| `DisableSpeaker()` | `void` | غیرفعال‌سازی بلندگو |
| `ToggleSpeaker()` | `bool` | تغییر وضعیت بلندگو |
| `IsPeerSpeaking(peerId)` | `bool` | آیا کاربر در حال صحبت است؟ |
| `IsPeerSpeaking(peerId, out level)` | `bool` | سطح RMS را هم برمی‌گرداند |
| `Dispose()` | `void` | آزادسازی منابع |

### Properties

| Property | Type | توضیحات |
|----------|------|---------|
| `State` | `VoiceClientState` | وضعیت فعلی اتصال |
| `IsConnected` | `bool` | آیا متصل است؟ |
| `IsInRoom` | `bool` | آیا در اتاق است؟ |
| `IsMicEnabled` | `bool` | آیا میکروفن فعال است؟ |
| `CurrentRoom` | `string?` | شناسه اتاق فعلی |
| `Peers` | `IReadOnlyCollection<string>` | لیست کاربران حاضر |

---

## VoiceConfig

| Property | Type | Default | توضیحات |
|----------|------|---------|---------|
| `Server` | `string` | — | آدرس سرور (مثال: `callem.cloudfort.ir`) |
| `ApiKey` | `string` | — | کلید API (`vc_live_...`) |
| `PeerId` | `string` | — | شناسه یکتای کاربر |
| `UseTls` | `bool?` | `null` | `null` یعنی WSS، مگر برای `localhost`، `*.local` و IP خالی. برای relay بدون TLS پشت دامنه `false` بگذارید |
| `SampleRate` | `int` | `48000` | نرخ نمونه‌برداری (Hz) |
| `AutoReconnect` | `bool` | `true` | اتصال مجدد خودکار |
| `MaxReconnectAttempts` | `int` | `5` | حداکثر تلاش reconnect |
| `ReconnectDelay` | `TimeSpan` | `2s` | فاصله بین تلاش‌ها |
| `EchoCancellation` | `bool` | `true` | حذف اکو |
| `NoiseSuppression` | `bool` | `true` | حذف نویز |
| `AutoGainControl` | `bool` | `true` | کنترل خودکار gain |
| `UseProtocolV2` | `bool` | `true` | مذاکرهٔ v2 (Opus + UDP احرازهویت‌شده)؛ `false` = قاب قدیمی PCM روی WebSocket |
| `TransportMode` | `TransportMode` | `Auto` | carrier صدا: `Auto` / `WebSocket` / `Udp` — بخش «حالت انتقال» |
| `UdpHostOverride` | `string` | `""` | پین کردن host یو‌دی‌پی به‌جای آدرس اعلامی رله |
| `UdpPortOverride` | `int` | `0` | پین کردن port؛ صفر = اعلامی |
| `UseOpus` | `bool` | `true` | Opus به‌جای PCM خام Int16 |
| `OpusFrameMilliseconds` | `int` | `20` | مقادیر مجاز: 2.5 / 5 / 10 / 20 / 40 / 60 |
| `OpusBitrate` | `int` | `24000` | bitrate هدف encoder (bits/s) |
| `OpusComplexity` | `int` | `10` | از 0 تا 10 |
| `EnableOpusDtx` / `EnableOpusFec` | `bool` | `true` | فشرده‌سازی سکوت / FEC درون‌باندی |
| `ExpectedPacketLossPercent` | `int` | `15` | درصد packet loss که encoder فرض می‌کند |
| `EnableNoiseGate` / `NoiseGateThreshold` / `NoiseGateHangover` | `bool` / `float` / `TimeSpan` | `true` / `0.012` / `220ms` | گیت قبل از encoder |
| `EnableSpatialAudio` / `SpatialMinDistance` / `SpatialMaxDistance` | `bool` / `float` / `float` | `true` / `1` / `60` | موقعیت هر peer و افت سطح، بر حسب متر |
| `UdpHandshakeTimeoutSeconds` | `int` | `5` | مهلت handshake روی UDP |

---

## Events

| Event | Type | توضیحات |
|-------|------|---------|
| `Connected` | `Action` | اتصال به سرور برقرار شد |
| `Disconnected` | `Action` | اتصال قطع شد |
| `Reconnecting` | `Action<int>` | تلاش برای اتصال مجدد (با شماره تلاش) |
| `AuthFailed` | `Action<string>` | احراز هویت ناموفق |
| `RoomJoined` | `Action<string>` | ورود به اتاق |
| `RoomLeft` | `Action<string>` | خروج از اتاق |
| `PeerJoined` | `Action<string>` | ورود کاربر جدید |
| `PeerLeft` | `Action<string>` | خروج کاربر |
| `PeerSpeaking` | `Action<string>` | کاربر شروع به صحبت کرد |
| `PeerStopped` | `Action<string>` | کاربر صحبت را متوقف کرد |
| `MicEnabled` | `Action` | میکروفن فعال شد |
| `MicDisabled` | `Action` | میکروفن غیرفعال شد |
| `Error` | `Action<Exception>` | خطا رخ داد |
| `StateChanged` | `Action<VoiceClientState>` | تغییر وضعیت اتصال |

---

## نکات مهم

### خلاصه پشتیبانی پلتفرم‌ها

| پلتفرم | ضبط/پخش | VoiceClient | نیاز به IAudioEngine سفارشی |
|--------|---------|-------------|---------------------------|
| **MAUI Android** | ✅ آماده | ✅ آماده | ❌ ندارد |
| **MAUI iOS** | ✅ آماده | ✅ آماده | ❌ ندارد |
| **MAUI Windows** | ✅ آماده | ✅ آماده | ❌ ندارد |
| **WPF** | ✅ آماده | ✅ آماده | ❌ ندارد (WASAPI داخلی) |
| **Avalonia** | ✅ آماده | ✅ آماده | ⚠️ برای Linux/macOS |
| **ASP.NET Core** | ❌ سمت سرور | ✅ آماده | ✅ HeadlessAudioEngine |
| **Blazor WASM** | ✅ مرورگر | ✅ از طریق JS Interop | ✅ SDK جاوااسکریپت |
| **Console** | ❌ بدون سخت‌افزار | ✅ آماده | ✅ HeadlessAudioEngine |
| **Unity** | ✅ از طریق Unity Audio | ✅ آماده | ✅ UnityAudioEngine (ارائه شده) |

### مجوزهای لازم

| پلتفرم | مجوز |
|--------|------|
| Android | `RECORD_AUDIO` (runtime) |
| iOS | `NSMicrophoneUsageDescription` (Info.plist) |
| Windows | میکروفن (از تنظیمات OS) |

### فرمت صوتی

- **PCM 16-bit signed integer**
- **Mono** (تک کاناله)
- **48,000 Hz** sample rate (پیش‌فرض)
- **Bitrate**: ~768 kbps (48000 × 16 × 1)

### سرور

سرور Go (`phonil-opus`) در آدرس `callem.cloudfort.ir` در دسترس است.  
برای راه‌اندازی سرور اختصاصی، `README-SDK.md` سرور را مطالعه کنید.
