#if ANDROID
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using Context = Android.Content.Context;

namespace Callum.Voice;

/// <summary>
/// Android foreground service that keeps the voice connection alive
/// when the app is in the background or the screen is locked.
/// </summary>
[Service(
    Name = "Callum.voice.VoiceForegroundService",
    Exported = false,
    ForegroundServiceType = (ForegroundService)128)] // TypeMicrophone (API 34)
public sealed class VoiceForegroundService : Service
{
    private const string ChannelId = "Callum_voice_call";
    private const string ChannelName = "Voice Call";
    private const int NotificationId = 9001;

    private static VoiceForegroundService? _instance;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        _instance = this;

        // Build and promote to foreground immediately (required within 5 s of start)
        var ctx = ApplicationContext;
        EnsureChannel(ctx);

        int icon = (int)Build.VERSION.SdkInt >= 21
            ? ctx.ApplicationInfo.Icon
            : Android.Resource.Drawable.SymDefAppIcon;
        if (icon == 0) icon = Android.Resource.Drawable.SymDefAppIcon;

        var notification = new NotificationCompat.Builder(ctx, ChannelId)
            .SetContentTitle("Callum Voice Chat")
            .SetContentText("Voice connection active")
            .SetSmallIcon(icon)
            .SetOngoing(true)
            .SetPriority(NotificationCompat.PriorityLow)
            .Build();

        if ((int)Build.VERSION.SdkInt >= 34) // Android 14 (UpsideDownCake)
        {
            StartForeground(NotificationId, notification, (ForegroundService)128);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }

        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        _instance = null;
        base.OnDestroy();
    }

    // ── Static helpers ──────────────────────────────────────────

    public static void Start(Context ctx)
    {
        if (_instance is not null) return;

        var intent = new Intent(ctx, typeof(VoiceForegroundService));

        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            ctx.StartForegroundService(intent);
        }
        else
        {
            ctx.StartService(intent);
        }
    }

    public static void Stop(Context ctx)
    {
        try
        {
            var inst = _instance;
            if (inst is null) return;
            inst.StopForeground(StopForegroundFlags.Remove);
            inst.StopSelf();
        }
        catch { }
        finally
        {
            _instance = null;
        }
    }

    private static void EnsureChannel(Context ctx)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;

        var mgr = ctx.GetSystemService(Context.NotificationService)
            as Android.App.NotificationManager;
        if (mgr is null) return;

        // Only create if channel doesn't exist
        if (mgr.GetNotificationChannel(ChannelId) is not null) return;

        var channel = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
        {
            Description = "Keeps voice chat alive in background"
        };
        channel.SetSound(null, null);
        mgr.CreateNotificationChannel(channel);
    }
}
#endif
