using System.Windows.Media.Animation;

namespace FSM3;

internal static class Motion
{
    internal static bool Enabled { get; set; } = true;
    internal static bool FollowSystem { get; set; }
    internal static bool Active => Enabled && (!FollowSystem || SystemParameters.ClientAreaAnimation) && RenderCapability.Tier > 0;

    // A normalized critically damped response with a finite, exact resting point.
    private sealed class Settle : EasingFunctionBase
    {
        protected override Freezable CreateInstanceCore() => new Settle();
        protected override double EaseInCore(double t)
        {
            const double rate = 7.4;
            return (1 - (1 + rate * t) * Math.Exp(-rate * t)) / (1 - (1 + rate) * Math.Exp(-rate));
        }
    }

    public static DoubleAnimation Ease(double to, int ms = 185, double? from = null) => new()
    {
        From = from, To = to, Duration = TimeSpan.FromMilliseconds(Active ? ms : 0),
        EasingFunction = new Settle { EasingMode = EasingMode.EaseIn }
    };

    // Always start at the displayed value, including while reversing an in-flight animation.
    // Store the destination as the base value so idle controls need no holding animation.
    internal static void To<T>(T target, DependencyProperty property, double to, int ms, double? from = null)
        where T : DependencyObject, IAnimatable
    {
        double start = from ?? (double)target.GetValue(property);
        // The animated properties here are owned by Motion. SetCurrentValue is a
        // transient coercion in WPF and can be lost when the previous clock stops.
        target.BeginAnimation(property, null);
        target.SetValue(property, to);
        if (!Active || ms <= 0 || !double.IsFinite(start) || Math.Abs(to - start) < .0001) return;
        var animation = Ease(to, ms, start);
        animation.FillBehavior = FillBehavior.Stop;
        target.BeginAnimation(property, animation);
    }

    internal static void Reset(FrameworkElement target)
    {
        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.Opacity = 1;
        target.RenderTransform = Transform.Identity;
    }

    internal static void Fade(FrameworkElement target, double to, int ms, Action? done = null, double? from = null)
    {
        double start = from ?? target.Opacity;
        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.Opacity = to;
        if (!Active || start == to) { done?.Invoke(); return; }
        var animation = new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(ms))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        if (done != null) animation.Completed += (_, _) => done();
        target.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    internal static void Move(FrameworkElement target, bool horizontal, double to, int ms, double? from = null)
    {
        if (target.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
            target.RenderTransform = shift = new TranslateTransform();
        var axis = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        var other = horizontal ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        To(shift, other, 0, ms);
        To(shift, axis, to, ms, from);
    }

    public static void Enter(FrameworkElement target, int distance = 10)
    {
        if (!Active) { Reset(target); return; }
        Move(target, false, 0, 300, distance);
        Fade(target, 1, 185, from: .48);
    }

    internal static void Button(Button button, bool hover, bool down)
    {
        if (button.Template?.FindName("Tint", button) is not Border tint) return;
        To(tint, UIElement.OpacityProperty, down ? 1 : hover ? .66 : 0, down ? 80 : 175);
        if (button.Template.FindName("Chrome", button) is FrameworkElement chrome)
        {
            if (chrome.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
            {
                chrome.RenderTransformOrigin = new Point(.5, .5);
                chrome.RenderTransform = scale = new ScaleTransform();
            }
            double value = down && Active ? 1 - Math.Clamp(2.6 / Math.Max(1, chrome.ActualWidth), .008, .045) : 1;
            To(scale, ScaleTransform.ScaleXProperty, value, down ? 90 : 265);
            To(scale, ScaleTransform.ScaleYProperty, value, down ? 90 : 265);
        }
    }
}
