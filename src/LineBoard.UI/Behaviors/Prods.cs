using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LineBoard.UI.Behaviors;

/// <summary>
/// One-shot attention prods, driven by a token from the
/// card view-model. A token that MOVES fires the prod; the initial binding of a token (old value
/// 0, which a view-model never produces) only arms it, so a container recreated for an existing
/// card does not replay the last prod.
///
/// Everything here is a render-time effect: a ScaleTransform on the clock and brushes set at
/// Animation priority on the band, released when the prod ends. No property that takes part in
/// layout is touched, so a prod never reflows the board. Colours come from the active skin
/// (KdsTimerPopAccent, KdsAgeFlash, KdsAgeFlashText); a skin without them simply shows the scale
/// pop / no flash rather than falling back to a hard-coded colour.
/// </summary>
public static class Prods
{
    public static readonly TimeSpan TimerPopDuration = TimeSpan.FromMilliseconds(800);
    public static readonly TimeSpan AgeFlashDuration = TimeSpan.FromMilliseconds(1000);
    public const double TimerPopPeakScale = 1.35;

    public static readonly AttachedProperty<int> TimerPopTokenProperty =
        AvaloniaProperty.RegisterAttached<Control, int>("TimerPopToken", typeof(Prods));
    public static readonly AttachedProperty<int> AgeFlashTokenProperty =
        AvaloniaProperty.RegisterAttached<Control, int>("AgeFlashToken", typeof(Prods));

    public static int  GetTimerPopToken(Control c)           => c.GetValue(TimerPopTokenProperty);
    public static void SetTimerPopToken(Control c, int value) => c.SetValue(TimerPopTokenProperty, value);
    public static int  GetAgeFlashToken(Control c)           => c.GetValue(AgeFlashTokenProperty);
    public static void SetAgeFlashToken(Control c, int value) => c.SetValue(AgeFlashTokenProperty, value);

    static Prods()
    {
        TimerPopTokenProperty.Changed.AddClassHandler<Control>((c, e) =>
        {
            if (IsArmedChange(e) && c is TextBlock tb) PlayTimerPop(tb);
        });
        AgeFlashTokenProperty.Changed.AddClassHandler<Control>((c, e) =>
        {
            if (IsArmedChange(e)) PlayAgeFlash(c);
        });
    }

    /// <summary>True when the token moved from one real value to another (not the first bind).</summary>
    internal static bool IsArmedChange(AvaloniaPropertyChangedEventArgs e) =>
        e.OldValue is int old && old != 0 && e.NewValue is int now && now != old;

    // ── Timer pop: the clock scales to 1.35x, hits the accent colour at the peak, eases back. ──

    /// <summary>Scales the timer text up to its peak and back while easing its colour to the skin's pop accent and back; both are render-only and released at the end.</summary>
    private static void PlayTimerPop(TextBlock tb)
    {
        if (tb.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            tb.RenderTransformOrigin = RelativePoint.Center;
            tb.RenderTransform = scale;
        }

        var baseColor = (tb.Foreground as ISolidColorBrush)?.Color;
        var accent    = FindColor(tb, "KdsTimerPopAccent");
        var brush     = new SolidColorBrush(baseColor ?? Colors.Transparent);
        IDisposable? hold = baseColor is not null && accent is not null
            ? tb.SetValue(TextBlock.ForegroundProperty, brush, BindingPriority.Animation)
            : null;

        Run(tb, TimerPopDuration, p =>
        {
            // ease-out over the whole timeline, peak at 25% of the timeline
            var e = EaseOut(p);
            var k = e < 0.25 ? e / 0.25 : 1 - (e - 0.25) / 0.75;
            scale.ScaleX = scale.ScaleY = 1 + (TimerPopPeakScale - 1) * k;
            if (hold is not null) brush.Color = Lerp(baseColor!.Value, accent!.Value, k);
        }, () =>
        {
            scale.ScaleX = scale.ScaleY = 1;
            hold?.Dispose();
        });
    }

    // ── Age flash: the band starts at the flash colour with dark text and eases into its new colour. ──

    /// <summary>Snaps the band to the flash colour (dark text on its labels) and eases back to the band's real colours; needs a Border or Panel band and the KdsAgeFlash resource.</summary>
    private static void PlayAgeFlash(Control band)
    {
        var flash     = FindColor(band, "KdsAgeFlash");
        if (flash is null) return;
        var flashText = FindColor(band, "KdsAgeFlashText");

        var backgroundProperty = band switch
        {
            Border => Border.BackgroundProperty,
            Panel  => Panel.BackgroundProperty,
            _      => null,
        };
        if (backgroundProperty is null) return;

        var baseBackground = (band.GetValue(backgroundProperty) as ISolidColorBrush)?.Color
                             ?? Color.FromArgb(0, flash.Value.R, flash.Value.G, flash.Value.B);
        var bgBrush = new SolidColorBrush(flash.Value);
        var holds   = new List<IDisposable> { band.SetValue(backgroundProperty, bgBrush, BindingPriority.Animation)! };

        var texts = new List<(TextBlock tb, SolidColorBrush brush, Color from, Color to)>();
        if (flashText is not null)
        {
            foreach (var tb in band.GetVisualDescendants().OfType<TextBlock>())
            {
                if (tb.Foreground is not ISolidColorBrush fg) continue;
                var b = new SolidColorBrush(flashText.Value);
                holds.Add(tb.SetValue(TextBlock.ForegroundProperty, b, BindingPriority.Animation)!);
                texts.Add((tb, b, flashText.Value, fg.Color));
            }
        }

        // The ease-to colours are re-read every frame from the NON-animated value: the flash can
        // start before the card's new urgency class restyles the band (the amber bands
        // take dark text), and a colour captured at the start would ease to the OLD one and
        // then snap when the hold is released.
        Run(band, AgeFlashDuration, p =>
        {
            var e = EaseOut(p);
            var bgTo = (band.GetBaseValue(backgroundProperty).GetValueOrDefault() as ISolidColorBrush)?.Color ?? baseBackground;
            bgBrush.Color = Lerp(flash.Value, bgTo, e);
            foreach (var (tb, b, from, to) in texts)
                b.Color = Lerp(from, (tb.GetBaseValue(TextBlock.ForegroundProperty).GetValueOrDefault() as ISolidColorBrush)?.Color ?? to, e);
        }, () =>
        {
            foreach (var h in holds) h.Dispose();
        });
    }

    // ── plumbing ──

    /// <summary>Drives <paramref name="frame"/> with progress 0..1 on each animation frame for <paramref name="duration"/>, stopping early if the control leaves the visual tree; <paramref name="done"/> always runs once (immediately when there is no top level).</summary>
    private static void Run(Control owner, TimeSpan duration, Action<double> frame, Action done)
    {
        var top = TopLevel.GetTopLevel(owner);
        if (top is null) { done(); return; }

        TimeSpan? start = null;
        void Step(TimeSpan t)
        {
            start ??= t;
            var p = Math.Clamp((t - start.Value).TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
            frame(p);
            if (p < 1 && owner.GetVisualRoot() is not null) top.RequestAnimationFrame(Step);
            else done();
        }
        frame(0);
        top.RequestAnimationFrame(Step);
    }

    private static Color? FindColor(Control c, string key) =>
        c.TryFindResource(key, out var value) && value is ISolidColorBrush b ? b.Color : null;

    private static double EaseOut(double p) => 1 - Math.Pow(1 - p, 3);

    private static Color Lerp(Color a, Color b, double k)
    {
        k = Math.Clamp(k, 0, 1);
        static byte L(byte x, byte y, double k) => (byte)Math.Round(x + (y - x) * k);
        return Color.FromArgb(L(a.A, b.A, k), L(a.R, b.R, k), L(a.G, b.G, k), L(a.B, b.B, k));
    }
}
