using System;
using System.Globalization;
using FluentAssertions;
using OmenCore.Localization;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// The active-mode badge on the OMEN controls page (AdvancedView, bound to
    /// SystemControlViewModel.CurrentPerformanceModeIndicator). It used to show the canonical
    /// name raw, so the zh UI read "Default" (GitHub #199 state) and "Balanced"/"Quiet"/
    /// "Performance" in English. English keeps upstream's texts, including the distinct
    /// "Default" for a saved mode that was not applied at startup.
    /// </summary>
    public class DisplayNamesPerformanceModeTests
    {
        [Fact]
        public void IndicatorName_English_KeepsUpstreamWords()
        {
            WithCulture("en", () =>
            {
                DisplayNames.PerformanceModeIndicatorName("Default").Should().Be("Default");
                DisplayNames.PerformanceModeIndicatorName("Quiet").Should().Be("Quiet");
                DisplayNames.PerformanceModeIndicatorName("Balanced").Should().Be("Balanced");
                DisplayNames.PerformanceModeIndicatorName("Performance").Should().Be("Performance");
                DisplayNames.PerformanceModeIndicatorName("Auto").Should().Be("Balanced");
                DisplayNames.PerformanceModeIndicatorName("My mode").Should().Be("My mode");
                DisplayNames.PerformanceModeIndicatorName(null).Should().BeEmpty();
            });
        }

        [Fact]
        public void IndicatorName_Chinese_MapsTheSavedModeNotAppliedWordToo()
        {
            WithCulture("zh", () =>
            {
                DisplayNames.PerformanceModeIndicatorName("Default").Should().Be("默认",
                    "the #199 firmware-default state must not stay an English literal in the badge");
                DisplayNames.PerformanceModeIndicatorName("Quiet").Should().Be("静音");
                DisplayNames.PerformanceModeIndicatorName("Balanced").Should().Be("平衡");
                DisplayNames.PerformanceModeIndicatorName("Performance").Should().Be("狂暴");
                DisplayNames.PerformanceModeIndicatorName("Turbo").Should().Be("狂暴");
                DisplayNames.PerformanceModeIndicatorName("My mode").Should().Be("My mode",
                    "user-defined mode names pass through unchanged");
            });
        }

        [Fact]
        public void FirmwareDefaultLabel_IsTranslatedInEveryCulture()
        {
            WithCulture("ru", () => Strings.PerformanceMode_FirmwareDefault.Should().Be("По умолчанию"));
            WithCulture("tr", () => Strings.PerformanceMode_FirmwareDefault.Should().Be("Varsayılan"));
        }

        private static void WithCulture(string name, Action body)
        {
            var original = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            try
            {
                body();
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        }
    }
}
