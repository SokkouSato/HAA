using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Centralized UI motion controller respecting Settings -> 过渡动画 ("Normal" / "Fast" / "None").
/// </summary>
public static class TransitionHelper
{
    public static string CurrentSpeed { get; private set; } = "Normal";

    public static void SetSpeed(string? speed)
    {
        CurrentSpeed = speed switch
        {
            "Fast" or "快速" => "Fast",
            "None" or "关闭" => "None",
            _ => "Normal"
        };
    }

    public static TimeSpan Duration => CurrentSpeed switch
    {
        "Fast" => TimeSpan.FromMilliseconds(150),
        "None" => TimeSpan.Zero,
        _ => TimeSpan.FromMilliseconds(280)
    };

    public static void AnimateEntrance(UIElement element, double offsetY = 6, double offsetX = 0)
    {
        var dur = Duration;
        if (dur <= TimeSpan.Zero)
        {
            element.Opacity = 1;
            element.RenderTransform = Transform.Identity;
            return;
        }

        var transform = element.RenderTransform as TranslateTransform;
        if (transform is null || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        element.Opacity = 0;
        var opacityAnim = new DoubleAnimation(0, 1, new Duration(dur)) { EasingFunction = ease };
        element.BeginAnimation(UIElement.OpacityProperty, opacityAnim);

        if (Math.Abs(offsetX) > 0.1)
        {
            transform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(offsetX, 0, new Duration(dur)) { EasingFunction = ease });
        }
        if (Math.Abs(offsetY) > 0.1)
        {
            transform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(offsetY, 0, new Duration(dur)) { EasingFunction = ease });
        }
    }

    public static void SmoothBringIntoView(ScrollViewer? viewer, FrameworkElement? target)
    {
        if (viewer is null || target is null)
            return;

        if (!target.IsLoaded || viewer.ScrollableHeight <= 0)
        {
            viewer.UpdateLayout();
            if (!target.IsLoaded || viewer.ScrollableHeight <= 0)
                return;
        }

        try
        {
            var pt = target.TranslatePoint(new Point(0, 0), viewer);
            var desiredOffset = Math.Clamp(viewer.VerticalOffset + pt.Y - 8, 0, viewer.ScrollableHeight);
            var currentOffset = viewer.VerticalOffset;
            if (Math.Abs(desiredOffset - currentOffset) < 1)
                return;

            if (Duration <= TimeSpan.Zero)
            {
                viewer.ScrollToVerticalOffset(desiredOffset);
                return;
            }

            var scrollDur = TimeSpan.FromMilliseconds(
                Math.Clamp(Duration.TotalMilliseconds * 0.9, 80, 260));
            var anim = new DoubleAnimation(currentOffset, desiredOffset, new Duration(scrollDur))
            {
                EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
            };

            // Animate via clean proxy property so manual mouse-wheel scrolling stays responsive afterwards.
            var proxy = new ScrollOffsetProxy(viewer);
            anim.Completed += (_, _) => viewer.ScrollToVerticalOffset(desiredOffset);
            proxy.BeginAnimation(ScrollOffsetProxy.OffsetProperty, anim);
        }
        catch
        {
        }
    }

    private sealed class ScrollOffsetProxy(ScrollViewer viewer) : FrameworkElement
    {
        public static readonly DependencyProperty OffsetProperty = DependencyProperty.Register(
            nameof(Offset),
            typeof(double),
            typeof(ScrollOffsetProxy),
            new PropertyMetadata(0.0, (d, e) => ((ScrollOffsetProxy)d).OnOffsetChanged((double)e.NewValue)));

        public double Offset
        {
            get => (double)GetValue(OffsetProperty);
            set => SetValue(OffsetProperty, value);
        }

        private void OnOffsetChanged(double val) => viewer.ScrollToVerticalOffset(val);
    }
}
