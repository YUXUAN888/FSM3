using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace FSM3;

// Keep the scrollbar, keyboard, text inputs and direct touch manipulation native.
internal sealed class WheelMotion
{
    private static readonly ConditionalWeakTable<ScrollViewer, WheelMotion> Instances = new();
    private readonly ScrollViewer viewer;
    private double position, destination, velocity;
    private long lastFrame;
    private bool moving;

    private WheelMotion(ScrollViewer control)
    {
        viewer = control;
        viewer.Unloaded += (_, _) => Stop();
        viewer.PreviewMouseDown += (_, _) => Stop();
        viewer.PreviewKeyDown += (_, _) => Stop();
        viewer.PreviewTouchDown += (_, _) => Stop();
        viewer.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource != viewer || !moving) return;
            // A virtualized list refines its extent as rows come into view. Keep the pending input.
            if (viewer.ScrollableHeight <= 0) { Stop(); return; }
            if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
            {
                position = Math.Clamp(position, 0, viewer.ScrollableHeight);
                destination = Math.Clamp(destination, 0, viewer.ScrollableHeight);
            }
        };
    }

    internal static void OnWheel(object sender, MouseWheelEventArgs args)
    {
        if (!Motion.Active || Keyboard.Modifiers != ModifierKeys.None || args.Delta == 0 ||
            SystemParameters.WheelScrollLines == 0 || args.OriginalSource is not DependencyObject node) return;
        for (; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is TextBox or ComboBox or PasswordBox) return;
            if (node is not ScrollViewer scroll || scroll.ScrollableHeight <= 0) continue;
            if (scroll.CanContentScroll && (scroll.TemplatedParent is not ListBox list ||
                VirtualizingPanel.GetScrollUnit(list) != ScrollUnit.Pixel)) return;
            double step = SystemParameters.WheelScrollLines < 0 ? scroll.ViewportHeight * .9 :
                Math.Min(scroll.ViewportHeight * .9, SystemParameters.WheelScrollLines * 22.0);
            var motion = Instances.GetValue(scroll, value => new WheelMotion(value));
            args.Handled = motion.Scroll(-args.Delta / 120d * step);
            if (args.Handled) return;
        }
    }

    private bool Scroll(double delta)
    {
        if (!moving) position = destination = viewer.VerticalOffset;
        if (Math.Sign(delta) != Math.Sign(destination - position) && moving)
        {
            destination = position;
            velocity = 0;
        }
        destination = Math.Clamp(destination + delta, 0, viewer.ScrollableHeight);
        if (Math.Abs(position - destination) < .01) { Stop(); return false; }
        if (!moving)
        {
            moving = true;
            lastFrame = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += Render;
        }
        return true;
    }

    private void Render(object? sender, EventArgs e)
    {
        if (!viewer.IsVisible || !Motion.Active) { Stop(); return; }
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds;
        lastFrame = now;
        // Exact damped spring step. Retargeting keeps velocity instead of restarting each wheel tick.
        const double rate = 32;
        double displacement = position - destination;
        double impulse = velocity + rate * displacement;
        double damping = Math.Exp(-rate * elapsed);
        position = destination + (displacement + impulse * elapsed) * damping;
        velocity = (velocity - rate * impulse * elapsed) * damping;
        if (Math.Abs(destination - position) < .12 && Math.Abs(velocity) < 4)
        {
            position = destination;
            Stop();
        }
        viewer.ScrollToVerticalOffset(Math.Clamp(position, 0, viewer.ScrollableHeight));
    }

    private void Stop()
    {
        if (!moving) return;
        moving = false;
        velocity = 0;
        CompositionTarget.Rendering -= Render;
    }
}
