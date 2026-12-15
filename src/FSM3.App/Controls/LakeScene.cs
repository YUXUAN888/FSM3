using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace FSM3;

/// <summary>The same lake in daylight and moonlight. Only opacity changes during a theme transition.</summary>
public sealed class LakeScene : FrameworkElement
{
    private static readonly Lazy<BitmapImage> Day = new(() => Read("LakeDay"));
    private static readonly Lazy<BitmapImage> Night = new(() => Read("LakeNight"));
    private readonly DrawingGroup moonlight = new();
    private static readonly (double X, double Y)[] Reflections =
        [(.276, .723), (.411, .773), (.179, .684), (.355, .817)];
    private static readonly Brush Glow = MakeGlow();
    private readonly DrawingGroup[] glints = Reflections.Select(_ => new DrawingGroup { Opacity = 0 }).ToArray();
    private bool initialized, dark;

    public LakeScene()
    {
        IsHitTestVisible = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += (_, _) => { Refresh(); Shimmer(); };
        Unloaded += (_, _) => StopShimmer();
    }

    private static Brush MakeGlow()
    {
        var gradient = new RadialGradientBrush(Colors.White, Color.FromArgb(0, 245, 255, 255));
        gradient.Freeze();
        return gradient;
    }

    // One short reflection across the lake on entry. Nothing runs continuously in the background.
    private void Shimmer()
    {
        StopShimmer();
        if (!Motion.Active || !IsVisible) return;
        for (int i = 0; i < glints.Length; i++)
        {
            var flicker = new DoubleAnimation(0, .76, TimeSpan.FromMilliseconds(490))
            {
                BeginTime = TimeSpan.FromMilliseconds(230 + i * 315),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                AutoReverse = true, FillBehavior = FillBehavior.Stop
            };
            glints[i].BeginAnimation(DrawingGroup.OpacityProperty, flicker);
        }
    }

    private void StopShimmer()
    {
        foreach (var glint in glints) glint.BeginAnimation(DrawingGroup.OpacityProperty, null);
    }

    private static BitmapImage Read(string name)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri($"pack://application:,,,/FSM3.10;component/Assets/{name}.png");
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public void Refresh()
    {
        if (initialized && dark == App.Dark && Motion.Active) return;
        double from = moonlight.Opacity;
        bool animate = initialized && IsVisible && Motion.Active;
        dark = App.Dark;
        initialized = true;
        double target = dark ? 1 : 0;
        moonlight.Opacity = target;
        if (!animate || Math.Abs(from - target) < .001)
        {
            moonlight.BeginAnimation(DrawingGroup.OpacityProperty, null);
            return;
        }
        Shimmer();
        moonlight.BeginAnimation(DrawingGroup.OpacityProperty,
            new DoubleAnimation(from, dark ? 1 : 0, TimeSpan.FromMilliseconds(360))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
    }

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = new Rect(RenderSize);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var image = Day.Value;
        var scale = Math.Max(bounds.Width / image.PixelWidth, bounds.Height / image.PixelHeight);
        double width = image.PixelWidth * scale, height = image.PixelHeight * scale;
        // Preserve the roof line and open sky as the window changes aspect ratio.
        var target = new Rect((bounds.Width - width) * .6, (bounds.Height - height) * .3, width, height);
        dc.PushClip(new RectangleGeometry(bounds, 17, 17));
        dc.DrawImage(image, target);
        using (var overlay = moonlight.Open()) overlay.DrawImage(Night.Value, target);
        dc.DrawDrawing(moonlight);
        for (int i = 0; i < glints.Length; i++)
        {
            var (x, y) = Reflections[i];
            var center = new Point(target.Left + x * width, target.Top + y * height);
            using (var reflection = glints[i].Open())
            {
                reflection.DrawEllipse(Glow, null, center, 14, 1.5);
                reflection.DrawEllipse(Glow, null, center, 2.4, 2.4);
            }
            dc.DrawDrawing(glints[i]);
        }
        dc.Pop();
    }
}
