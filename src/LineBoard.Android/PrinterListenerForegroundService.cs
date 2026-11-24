using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Services;
using LineBoard.UI;

namespace LineBoard.Android;

[Service(
    Name = "agency.buildbridge.lineboard.PrinterListenerForegroundService",
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public class PrinterListenerForegroundService : Service
{
    private const int NotificationId = 1001;
    private const string ChannelId = "lineboard.printer.listener";

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        EnsureChannel();
        StartForeground(NotificationId, BuildNotification());

        AndroidBootstrap.EnsureServices();
        App.Services.GetRequiredService<IPrinterListenerService>().Start();
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        App.Services.GetRequiredService<IPrinterListenerService>().Stop();
        base.OnDestroy();
    }

    private void EnsureChannel()
    {
        // Channels are Android 8+. Older devices (Android 7.1, API 25) run without one.
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = (NotificationManager?)GetSystemService(NotificationService);
        if (nm is null) return;
        var existing = nm.GetNotificationChannel(ChannelId);
        if (existing != null) return;
        var channel = new NotificationChannel(ChannelId, "KDS Printer Listener", NotificationImportance.Low)
        {
            Description = "Keeps the kitchen ticket listener alive while the KDS is running."
        };
        nm.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification()
    {
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
#pragma warning disable CA1422 // the channel-less constructor is the only one API 25 has
            : new Notification.Builder(this);
#pragma warning restore CA1422
        return builder
            .SetContentTitle("LineBoard")
            .SetContentText("Listening for kitchen tickets on TCP:9100")
            .SetOngoing(true)
            .SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo)
            .Build();
    }
}
