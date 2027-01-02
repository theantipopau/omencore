using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.IO;
using FluentAssertions;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// The shared styles drive hover, press and toggle states through <see cref="Motion"/>. An element that is not on
    /// screen must take the state at once: a page opens with its switches in place instead of sliding them.
    /// </summary>
    [Collection("NonParallel")]
    public class MotionTests
    {
        private static void RunSta(Action action)
        {
            Exception? failure = null;
            var thread = new Thread(() => { try { action(); } catch (Exception ex) { failure = ex; } });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            if (failure != null) throw new InvalidOperationException("STA work failed", failure);
        }

        private static ResourceDictionary Styles()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
            return OmenCoreApp.Tests.Resources.StyleSheet.Parse(Path.Combine(dir!.FullName, "src", "OmenCoreApp", "Styles", "ModernStyles.xaml"));
        }

        [Theory]
        [InlineData("ModernToggleButton", 20)]
        [InlineData("Omen.Toggle.Switch.Wide", 24)]
        public void Switch_BeforeItIsShown_TakesItsPositionAtOnce(string style, double on) => RunSta(() =>
        {
            var toggle = new ToggleButton { Style = (Style)Styles()[style], IsChecked = true };
            toggle.ApplyTemplate();
            var thumb = (Border)toggle.Template.FindName("Thumb", toggle);
            ((TranslateTransform)thumb.RenderTransform).X.Should().Be(on);

            toggle.IsChecked = false;
            ((TranslateTransform)thumb.RenderTransform).X.Should().Be(0);
        });

        [Fact]
        public void Button_FollowsItsBackground() => RunSta(() =>
        {
            var styles = Styles();
            var button = new Button { Style = (Style)styles["PresetButton"], Background = Brushes.Green };
            button.ApplyTemplate();
            var border = (Border)button.Template.FindName("Bg", button);
            border.Background.Should().BeSameAs(Brushes.Green);

            button.Background = Brushes.Blue;
            border.Background.Should().BeSameAs(Brushes.Blue, "a style trigger that changes the button must reach the border");
        });
    }
}
