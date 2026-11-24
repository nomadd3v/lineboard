using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Services;
using LineBoard.UI;

namespace LineBoard.Android;

[Activity(
    Label = "LineBoard",
    Theme = "@style/Theme.AppCompat.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleInstance,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
// Fire TV / Android TV home-row entry; the plain LAUNCHER entry comes from MainLauncher.
[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { "android.intent.category.LEANBACK_LAUNCHER" })]
public class MainActivity : AvaloniaMainActivity<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        AndroidBootstrap.EnsureServices();
        return base.CustomizeAppBuilder(builder);
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        Window?.SetBackgroundDrawable(new global::Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.Black));
        App.Services.GetRequiredService<IPosFeedService>().Start();
        // LAN settings page on WebSettingsPort (8080): settings, logs and LICENSE (paste a licence).
        AndroidBootstrap.StartWebSettingsOnce();
        // Listen now (a background socket task, idempotent) but start the keep-alive service only
        // once the board has finished its first layout: the service's OnStartCommand runs on the
        // main thread, and a slow cold start (many restored tickets on a low-end device) can hold it past
        // Android's 20 s service deadline, which shows "LineBoard isn't responding".
        App.Services.GetRequiredService<IPrinterListenerService>().Start();
        Avalonia.Threading.Dispatcher.UIThread.Post(StartPrinterListenerService,
            Avalonia.Threading.DispatcherPriority.ApplicationIdle);
    }

    protected override void OnDestroy()
    {
        App.Services.GetService<IPosFeedService>()?.Stop();
        base.OnDestroy();
    }

    // TV remote: OK becomes Return (bumps on the board, presses the focused control in Settings);
    // Back becomes Escape so it closes Settings / Trash and never exits the KDS; a TV remote's
    // Menu and media buttons become F-keys that TvRemote maps to Settings, Recall, In progress and
    // Bump item. Avalonia does not translate the media keycodes itself.
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is { Action: KeyEventActions.Down, RepeatCount: 0 })
            global::Android.Util.Log.Info("LineBoardKey", $"{e.KeyCode} src={e.Source} dev={e.DeviceId}");
        // Long-press OK (~0.7 s) opens Settings too: some remotes have no Menu button, or the TV
        // keeps it. A short OK still bumps - Enter is sent on release, so the press is a bit later.
        if (e is { KeyCode: Keycode.DpadCenter })
        {
            if (e.Action == KeyEventActions.Down)
            {
                if (e.RepeatCount == 0) { _okDown = e.DownTime; _okLong = false; }
                else if (!_okLong && (e.IsLongPress || e.EventTime - _okDown >= 700))
                {
                    _okLong = true;
                    Tap(Keycode.F9, e);
                }
                return true;
            }
            if (e.Action == KeyEventActions.Up)
            {
                if (!_okLong) Tap(Keycode.Enter, e);
                return true;
            }
        }
        var mapped = e?.KeyCode switch
        {
            Keycode.Back             => Keycode.Escape,
            Keycode.Menu             => Keycode.F9,
            Keycode.MediaRewind      => Keycode.F6,
            Keycode.MediaPlayPause   => Keycode.F7,
            Keycode.MediaFastForward => Keycode.F8,
            _ => (Keycode?)null,
        };
        if (e is not null && mapped is { } k)
            e = new KeyEvent(e.DownTime, e.EventTime, e.Action, k, e.RepeatCount, e.MetaState);
        return base.DispatchKeyEvent(e);
    }

    private long _okDown;
    private bool _okLong;

    private void Tap(Keycode key, KeyEvent like)
    {
        base.DispatchKeyEvent(new KeyEvent(like.DownTime, like.EventTime, KeyEventActions.Down, key, 0, like.MetaState));
        base.DispatchKeyEvent(new KeyEvent(like.DownTime, like.EventTime, KeyEventActions.Up, key, 0, like.MetaState));
    }

    private void StartPrinterListenerService()
    {
        try
        {
            // Plain StartService: the activity is in the foreground, so it is allowed, and the
            // service promotes itself with StartForeground. StartForegroundService carries a 10 s
            // deadline that a slow cold start (16 s on a low-end tablet) blows, crashing the app.
            StartService(new Intent(this, typeof(PrinterListenerForegroundService)));
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Error("LineBoard", $"Foreground service failed to start: {ex.Message}");
        }
    }
}
