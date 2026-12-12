using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace ExpertNormCAD
{
    public static class UiSpotlightHighlighter
    {
        public static void Highlight(
            Control target,
            string? nextStepHint = null,
            TextBlock? nextStepLabel = null,
            int durationSeconds = 7)
        {
            if (target == null) return;

            if (nextStepLabel != null && !string.IsNullOrWhiteSpace(nextStepHint))
                nextStepLabel.Text = $"👉 Подсказка: {nextStepHint}";

            var origBrush = target.BorderBrush;
            var origThickness = target.BorderThickness;
            var origEffect = target.Effect;

            var pulseBrush = new SolidColorBrush(Color.FromRgb(250, 204, 21));
            target.BorderBrush = pulseBrush;
            target.BorderThickness = new Thickness(2.5);
            target.Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(250, 204, 21),
                BlurRadius = 18,
                ShadowDepth = 0,
                Opacity = 0.95
            };

            var anim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.25,
                Duration = TimeSpan.FromMilliseconds(400),
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(durationSeconds))
            };

            void Restore()
            {
                pulseBrush.BeginAnimation(Brush.OpacityProperty, null);
                target.BorderBrush = origBrush;
                target.BorderThickness = origThickness;
                target.Effect = origEffect;
            }

            anim.Completed += (_, _) => Restore();

            if (target is Button btn)
            {
                RoutedEventHandler? clickHandler = null;
                clickHandler = (_, _) =>
                {
                    btn.Click -= clickHandler;
                    Restore();
                };
                btn.Click += clickHandler;
            }

            pulseBrush.BeginAnimation(Brush.OpacityProperty, anim);
        }

        public static void HighlightControl(Control target, string? hintText = null, TextBlock? statusLabel = null, int durationSeconds = 7)
            => Highlight(target, hintText, statusLabel, durationSeconds);
    }
}
