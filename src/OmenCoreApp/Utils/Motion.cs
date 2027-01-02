using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace OmenCore.Utils
{
    /// <summary>
    /// Short transitions for style triggers. A template sets <c>u:Motion.Background</c> where it used to set
    /// <c>Background</c>, and the change fades instead of jumping; the trigger itself stays a plain setter, so leaving
    /// the state fades back by itself and a quick in-and-out continues from the colour on screen.
    ///
    /// Everything here checks <see cref="MotionPreference.IsReduced"/> at the moment of the change, so the setting works
    /// at once, and nothing moves on an element that is not on screen yet (a page opens with its toggles in place).
    /// Use the brush properties only inside control templates: they write the element's own value, which would replace
    /// one set on the element in a view.
    /// </summary>
    public static class Motion
    {
        private static readonly Duration Fast = new(TimeSpan.FromMilliseconds(120));
        private static readonly Duration Entrance = new(TimeSpan.FromMilliseconds(200));
        private static readonly IEasingFunction EaseOut = CreateEase();

        private static IEasingFunction CreateEase()
        {
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private static DependencyProperty Register<T>(string name, T defaultValue, PropertyChangedCallback changed) =>
            DependencyProperty.RegisterAttached(name, typeof(T), typeof(Motion), new PropertyMetadata(defaultValue, changed));

        public static readonly DependencyProperty BackgroundProperty = Register<Brush?>("Background", null,
            (d, e) => FadeBrush(d, Border.BackgroundProperty, e.NewValue as Brush));
        public static void SetBackground(DependencyObject d, Brush? value) => d.SetValue(BackgroundProperty, value);
        public static Brush? GetBackground(DependencyObject d) => (Brush?)d.GetValue(BackgroundProperty);

        public static readonly DependencyProperty BorderBrushProperty = Register<Brush?>("BorderBrush", null,
            (d, e) => FadeBrush(d, Border.BorderBrushProperty, e.NewValue as Brush));
        public static void SetBorderBrush(DependencyObject d, Brush? value) => d.SetValue(BorderBrushProperty, value);
        public static Brush? GetBorderBrush(DependencyObject d) => (Brush?)d.GetValue(BorderBrushProperty);

        /// <summary>Horizontal offset in pixels, for a switch thumb.</summary>
        public static readonly DependencyProperty OffsetXProperty = Register("OffsetX", 0.0,
            (d, e) => MoveTransform<TranslateTransform>(d, (double)e.NewValue, TranslateTransform.XProperty));
        public static void SetOffsetX(DependencyObject d, double value) => d.SetValue(OffsetXProperty, value);
        public static double GetOffsetX(DependencyObject d) => (double)d.GetValue(OffsetXProperty);

        /// <summary>Scale around the element's RenderTransformOrigin, for a pressed button.</summary>
        public static readonly DependencyProperty ScaleProperty = Register("Scale", 1.0,
            (d, e) => MoveTransform<ScaleTransform>(d, (double)e.NewValue, ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty));
        public static void SetScale(DependencyObject d, double value) => d.SetValue(ScaleProperty, value);
        public static double GetScale(DependencyObject d) => (double)d.GetValue(ScaleProperty);

        /// <summary>Fades a card in and lifts it 8 px when it is first shown.</summary>
        public static readonly DependencyProperty EnterProperty = Register("Enter", false, OnEnterChanged);
        public static void SetEnter(DependencyObject d, bool value) => d.SetValue(EnterProperty, value);
        public static bool GetEnter(DependencyObject d) => (bool)d.GetValue(EnterProperty);

        private static void FadeBrush(DependencyObject d, DependencyProperty target, Brush? to)
        {
            if (d is not Border border) return;

            var from = border.GetValue(target) as SolidColorBrush;
            if (from == null || to is not SolidColorBrush solid || !CanAnimate(border))
            {
                border.SetValue(target, to);
                return;
            }

            // A fully transparent colour still has an RGB value (usually white); fade only the opacity of the other one.
            var start = from.Color;
            var end = solid.Color;
            if (start.A == 0) start = Color.FromArgb(0, end.R, end.G, end.B);
            if (end.A == 0) end = Color.FromArgb(0, start.R, start.G, start.B);

            var moving = new SolidColorBrush(start) { Opacity = solid.Opacity };
            border.SetValue(target, moving);
            var fade = new ColorAnimation(start, end, Fast) { EasingFunction = EaseOut };
            fade.Completed += (_, _) =>
            {
                // Back to the shared brush, unless another change has started its own fade since.
                if (ReferenceEquals(border.GetValue(target), moving)) border.SetValue(target, to);
            };
            moving.BeginAnimation(SolidColorBrush.ColorProperty, fade);
        }

        private static void MoveTransform<T>(DependencyObject d, double to, params DependencyProperty[] targets)
            where T : Transform, new()
        {
            if (d is not FrameworkElement element) return;
            if (element.RenderTransform is not T transform || transform.IsFrozen)
            {
                element.RenderTransform = transform = new T();
            }
            foreach (var target in targets) Animate(transform, target, to, Fast, CanAnimate(element));
        }

        private static void OnEnterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement element) return;
            element.Loaded -= OnEnterLoaded;
            if (e.NewValue is true) element.Loaded += OnEnterLoaded;
        }

        private static void OnEnterLoaded(object sender, RoutedEventArgs e)
        {
            var element = (FrameworkElement)sender;
            if (MotionPreference.IsReduced) return;

            var lift = new TranslateTransform();
            element.RenderTransform = lift;
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, Entrance) { EasingFunction = EaseOut });
            element.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, Entrance) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        }

        private static bool CanAnimate(FrameworkElement element) => element.IsVisible && element.IsLoaded && !MotionPreference.IsReduced;

        /// <summary>Animates from the value on screen, or sets the value at once when motion is off.</summary>
        internal static void Animate(IAnimatable target, DependencyProperty property, double to, Duration duration, bool animate)
        {
            if (animate)
            {
                target.BeginAnimation(property, new DoubleAnimation(to, duration) { EasingFunction = EaseOut });
                return;
            }
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, to);
        }
    }
}
