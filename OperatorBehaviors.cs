using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace YourApp.Behaviors
{
    /// <summary>
    /// Animates an element's Height to a bound value instead of jumping to it, e.g.
    /// <c>beh:AnimatedHeight.To="{Binding TrayFillHeight}"</c>. Give the element a starting Height
    /// (such as 0): WPF can't animate from the default of Auto (NaN).
    /// </summary>
    public static class AnimatedHeight
    {
        private static readonly Duration duration = new Duration(TimeSpan.FromMilliseconds(400));
        private static readonly IEasingFunction easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        public static readonly DependencyProperty ToProperty = DependencyProperty.RegisterAttached(
            "To", typeof(double), typeof(AnimatedHeight), new PropertyMetadata(0.0, onToChanged));

        public static double GetTo(DependencyObject element)
        {
            return (double)element.GetValue(ToProperty);
        }

        public static void SetTo(DependencyObject element, double value)
        {
            element.SetValue(ToProperty, value);
        }

        private static void onToChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var element = d as FrameworkElement;
            if (element == null) return;

            var to = Math.Max(0.0, (double)e.NewValue);

            // Respect Windows' "Show animations" setting: jump straight to the new height.
            if (!SystemParameters.ClientAreaAnimation)
            {
                element.BeginAnimation(FrameworkElement.HeightProperty, null);
                element.Height = to;
                return;
            }

            // Starts from wherever the current animation has got to, so rapid updates stay smooth.
            var animation = new DoubleAnimation(to, duration) { EasingFunction = easing };
            element.BeginAnimation(FrameworkElement.HeightProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
