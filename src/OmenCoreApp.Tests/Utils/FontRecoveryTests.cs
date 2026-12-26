using System;
using System.IO;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    public class FontRecoveryTests
    {
        private const string GlyphStack = "   at System.Windows.Media.GlyphTypeface.GlyphMetrics(UInt16* pGlyphIndices)";

        [Fact]
        public void OnlyAFileErrorFromTheFontCode_CountsAsAFontFailure()
        {
            FontRecovery.IsFontFailure(new FileNotFoundException(), GlyphStack).Should().BeTrue();
            FontRecovery.IsFontFailure(new FileNotFoundException(), "   at OmenCore.App.Main()").Should().BeFalse();
            FontRecovery.IsFontFailure(new InvalidOperationException(), GlyphStack).Should().BeFalse();
        }

        [Fact]
        public void OnlyTextWithTheBrokenFont_IsSwitched()
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var broken = new TextBlock { Text = "a", FontFamily = new FontFamily("Broken") };
                    var fine = new TextBlock { Text = "b", FontFamily = new FontFamily("Consolas") };
                    var panel = new StackPanel { Children = { broken, fine } };

                    FontRecovery.ReplaceBroken(panel, new FontFamily("Arial"), (t, _) => t.FontFamily.Source != "Broken").Should().Be(1);

                    broken.FontFamily.Source.Should().Be("Arial");
                    fine.FontFamily.Source.Should().Be("Consolas");
                    FontRecovery.Renders(new Typeface("Arial"), "Ag0").Should().BeTrue();
                }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure.Should().BeNull();
        }
    }
}
