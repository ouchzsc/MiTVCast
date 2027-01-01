using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast;

// A one-shot layer inside the main window. The device page and discovery remain live behind it.
internal sealed class StartupIntro : FrameworkElement
{
    private const double End = 2.2;
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private SoundPlayer? player;
    private bool prepared;
    private double time;

    // The four folds of the 34 × 28 device mark, in stroke order.
    private static readonly Geometry[] Strokes =
    {
        Geometry.Parse("M1 26V2L17 22 8 13V26Z"),
        Geometry.Parse("M1 2H6L17 13V22Z"),
        Geometry.Parse("M17 22V13L28 2H33Z"),
        Geometry.Parse("M33 2V26H26V13L17 22Z")
    };
    private static readonly Geometry Mark = Geometry.Parse("M1 26V2H6L17 13 28 2H33V26H26V13L17 22 8 13V26Z");
    private static readonly Color Red = Color.FromRgb(245, 19, 40);
    private static readonly Color Shadow = Color.FromRgb(189, 8, 24);
    private static readonly Color Highlight = Color.FromRgb(255, 45, 58);
    private static readonly SolidColorBrush Black = new(Color.FromRgb(11, 11, 12));

    public StartupIntro()
    {
        timer.Tick += (_, _) => Advance(clock.Elapsed.TotalSeconds);
        IsVisibleChanged += (_, _) => { if (!IsVisible && clock.IsRunning) Finish(); };
    }

    internal static bool Eligible(string[] args, bool motion, bool highContrast, bool remote) =>
        args.Length == 0 && motion && !highContrast && !remote;

    internal void Prepare()
    {
        if (prepared) return;
        prepared = true;
        Visibility = Visibility.Visible;
    }

    internal void Begin(bool foreground, bool sound = true)
    {
        if (Visibility != Visibility.Visible || clock.IsRunning) return;
        if (!foreground || !IsVisible) { Finish(); return; }
        if (sound)
        {
            // In-memory PCM goes through the normal Windows mixer, respecting app and device mute.
            // Never change the system volume or play a fallback sound on a missing resource.
            try
            {
                if (OpenSound() is Stream wave)
                {
                    player = new SoundPlayer(wave);
                    player.Load();
                    player.Play();
                }
            }
            catch (Exception) { StopSound(); }
        }
        clock.Start();
        timer.Start();
    }

    internal static Stream? OpenSound() =>
        typeof(StartupIntro).Assembly.GetManifestResourceStream("MiTVCast.Startup.wav");

    private void StopSound()
    {
        if (player == null) return;
        try { player.Stop(); }
        catch (Exception) { /* An audio device may disappear during playback. */ }
        player.Stream?.Dispose();
        player.Dispose();
        player = null;
    }

    internal void Finish()
    {
        if (Visibility != Visibility.Visible) return;
        clock.Stop();
        timer.Stop();
        StopSound();
        Visibility = Visibility.Collapsed;
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Finish();
    }

    private static double Ease(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    internal void Advance(double seconds)
    {
        if (seconds >= End) { Finish(); return; }
        time = seconds;
        // Fade the strokes first, so the device names never overlap the mark.
        Opacity = 1 - Ease((seconds - 1.85) / (End - 1.85));
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Black, null, new Rect(RenderSize));
        if (time <= 0 || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        if (time >= 1.9) return;
        dc.PushOpacity(1 - Ease((time - 1.5) / .4));
        double impact = Ease((time - .70) / .05) * (1 - Ease((time - .75) / .45));
        double scale = Math.Min(RenderSize.Width * .18 / 32, RenderSize.Height * .55 / 24)
            * (1 + .018 * impact + .09 * Ease((time - 1.5) / .4));
        dc.PushTransform(new TranslateTransform(RenderSize.Width / 2, RenderSize.Height / 2));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.PushTransform(new TranslateTransform(-17, -14));

        if (impact > 0)
        {
            var glow = new RadialGradientBrush(Color.FromArgb((byte)(80 * impact), 243, 12, 39), Color.FromArgb(0, 243, 12, 39));
            dc.DrawEllipse(glow, null, new Point(17, 14), 34, 25);
        }
        if (time >= .75)
        {
            dc.DrawGeometry(new SolidColorBrush(Red), null, Mark);
            dc.DrawGeometry(new SolidColorBrush(Shadow), null, Strokes[1]);
            dc.DrawGeometry(new SolidColorBrush(Highlight), null, Strokes[2]);
            if (impact > 0)
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(80 * impact), 255, 203, 174)), null, Mark);
        }
        else
        {
            Sweep(dc, 0, Red, new Point(0, 1), new Point(0, 0), time / .22);
            Sweep(dc, 1, Shadow, new Point(0, 0), new Point(1, 1), (time - .18) / .23);
            Sweep(dc, 2, Highlight, new Point(0, 1), new Point(1, 0), (time - .37) / .22);
            Sweep(dc, 3, Red, new Point(0, 0), new Point(0, 1), (time - .55) / .20);
        }
        dc.Pop();
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static void Sweep(DrawingContext dc, int index, Color color, Point from, Point to, double t)
    {
        if (t <= 0) return;
        if (t >= 1) { dc.DrawGeometry(new SolidColorBrush(color), null, Strokes[index]); return; }
        double edge = 1.32 * t;
        var light = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        light.GradientStops.Add(new GradientStop(color, edge - .32));
        light.GradientStops.Add(new GradientStop(Color.FromRgb(255, 138, 117), edge - .09));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(0, 244, 24, 42), edge));
        dc.DrawGeometry(light, null, Strokes[index]);
    }
}
