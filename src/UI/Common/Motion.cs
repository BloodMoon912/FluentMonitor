using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentMonitor
{
    /// <summary>
    /// The app's whole motion vocabulary: one entrance (fade + a short slide up) and the ONE
    /// rule that makes motion acceptable — <see cref="SystemEffects.AnimationsEnabled"/>.
    ///
    /// Where this comes from: the reference project (Salyts/Taskbar-Fluent-Media-Player) runs
    /// every one of its transitions through <c>MotionDuration(ms)</c>, which returns 0 when the
    /// system's 动画效果 switch is off, and eases with an exponential ease-out
    /// (<c>ExponentialEase(Exponent = 5, EaseOut)</c>, "about cubic-bezier(0.23, 1, 0.32, 1)").
    /// Both properties are reproduced here: <see cref="SlideFadeIn"/> reads the system switch on
    /// every call and simply lands on the final state when animation is not wanted, and
    /// <see cref="EaseOut"/> is the same curve.
    ///
    /// Deliberately NOT a general animation framework: motion only decorates a surface the user
    /// just caused to appear (a context menu, a settings page, a detail flyout). Anything that
    /// moves at tick rate, or that a value depends on, stays out of this class.
    /// </summary>
    internal static class Motion
    {
        private const int MenuMs = 140;
        private const int PageMs = 180;
        private const int FlyoutMs = 180;

        /// <summary>Entrance duration for the taskbar right-click menu.</summary>
        public static void MenuIn(FrameworkElement target) => SlideFadeIn(target, 6, MenuMs);

        /// <summary>Entrance duration for a settings page (the NavigationView page swap).</summary>
        public static void PageIn(FrameworkElement target) => SlideFadeIn(target, 10, PageMs);

        /// <summary>Entrance duration for a detail flyout (the acrylic card appearing).</summary>
        public static void FlyoutIn(FrameworkElement target) => SlideFadeIn(target, 10, FlyoutMs);

        /// <summary>Exponential ease-out, ≈ cubic-bezier(0.23, 1, 0.32, 1) — shared and frozen.</summary>
        public static readonly IEasingFunction EaseOut = Freeze(new ExponentialEase
        {
            Exponent = 5,
            EasingMode = EasingMode.EaseOut,
        });

        private static IEasingFunction Freeze(ExponentialEase ease)
        {
            ease.Freeze();
            return ease;
        }

        /// <summary>
        /// Fade in from transparent while sliding up by <paramref name="offsetY"/> DIP.
        ///
        /// The BASE values are the final state and the storyboard STOPS at the end
        /// (<c>FillBehavior.Stop</c>), so an interrupted run — or the zero-length run a
        /// reduced-motion session gets — leaves the element exactly where it belongs instead of
        /// frozen at its start value. That is the failure this shape exists to prevent: a
        /// <c>HoldEnd</c> animation on a menu that is opened twice would otherwise pin the
        /// opacity at whatever the first run ended on.
        /// </summary>
        public static void SlideFadeIn(FrameworkElement target, double offsetY, int ms)
        {
            if (target == null) return;

            // Restart, never continue: the same menu re-opened or the same page re-selected must
            // begin from the top, so drop whatever clock is still attached.
            target.BeginAnimation(UIElement.OpacityProperty, null);
            TranslateTransform slide = EnsureSlide(target, offsetY);
            if (slide != null && !slide.IsFrozen) slide.BeginAnimation(TranslateTransform.YProperty, null);

            target.Opacity = 1;
            if (slide != null && !slide.IsFrozen) slide.Y = 0;

            // 动画效果 OFF: the final state is already in place — this is the whole point.
            if (!SystemEffects.AnimationsEnabled) return;

            var duration = new Duration(TimeSpan.FromMilliseconds(ms));
            var ease = EaseOut;
            target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
            if (slide != null && !slide.IsFrozen)
            {
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offsetY, 0, duration)
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop,
                });
            }
        }

        /// <summary>
        /// The slide lives on the element's own RenderTransform, so it can only be used where
        /// nothing else owns one: an existing non-identity transform means the caller needs it for
        /// layout (or a parent already animates position), and stealing it would tear the layout
        /// apart. In that case the entrance degrades to a pure fade (returns null).
        /// </summary>
        private static TranslateTransform EnsureSlide(FrameworkElement target, double offsetY)
        {
            if (target.RenderTransform is TranslateTransform existing && !existing.IsFrozen) return existing;

            Transform current = target.RenderTransform;
            if (current != null && !current.Value.IsIdentity) return null;

            var created = new TranslateTransform(0, offsetY);
            target.RenderTransform = created;
            return created;
        }
    }
}
