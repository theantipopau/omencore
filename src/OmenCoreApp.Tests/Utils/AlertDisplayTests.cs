using System.Globalization;
using FluentAssertions;
using OmenCore.Services;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// R47 tests for the display-layer localization of Core <c>SystemAlert</c> objects. Core keeps the
    /// canonical English title/message (they feed threshold logging), while the dashboard list shows
    /// localized text via <see cref="AlertDisplay"/>. The numeric value must survive byte-for-byte
    /// (including a comma decimal separator if a producing thread ever emits one), and unknown shapes
    /// must fall back to the canonical English sentence instead of a half-parsed string.
    /// </summary>
    public class AlertDisplayTests : IDisposable
    {
        private readonly CultureInfo _originalUICulture = CultureInfo.CurrentUICulture;

        public AlertDisplayTests()
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh");
        }

        public void Dispose()
        {
            CultureInfo.CurrentUICulture = _originalUICulture;
        }

        private static bool HasCjk(string? value) => !string.IsNullOrEmpty(value) && value.Any(c => c >= 0x4E00 && c <= 0x9FFF);

        public static readonly string[] CanonicalTitles =
        {
            "High CPU Temperature",
            "Elevated CPU Temperature",
            "High GPU Temperature",
            "Elevated GPU Temperature",
            "High Power Consumption",
            "Battery Health Warning",
        };

        [Fact]
        public void LocalizeTitle_AllSixCanonicalAlerts_ShowChinese()
        {
            foreach (var title in CanonicalTitles)
            {
                var localized = AlertDisplay.LocalizeTitle(title);
                HasCjk(localized).Should().BeTrue($"title '{title}' must be localized under zh UI culture");
            }
        }

        [Fact]
        public void LocalizeTitle_UnknownTitle_PassesThrough()
        {
            AlertDisplay.LocalizeTitle("Some future upstream alert").Should().Be("Some future upstream alert");
        }

        [Theory]
        [InlineData("CPU temperature is 83.0°C.", "83.0", false)]
        [InlineData("CPU temperature is 83,0°C.", "83,0", false)]
        [InlineData("CPU temperature is 99.9°C. Consider improving cooling.", "99.9", true)]
        public void LocalizeMessage_CpuTemperature_PreservesValueAndUsesChinesePeriod(string canonical, string value, bool advice)
        {
            var localized = AlertDisplay.LocalizeMessage(canonical);

            localized.Should().Contain(value);
            localized.Should().NotContain("°C.");
            localized.Should().EndWith("。");
            if (advice)
            {
                localized.Should().Contain("建议改善散热");
            }
            else
            {
                localized.Should().NotContain("建议改善散热");
            }
        }

        [Theory]
        [InlineData("GPU temperature is 90.5°C.", "90.5", false)]
        [InlineData("GPU temperature is 90,5°C. Consider improving cooling.", "90,5", true)]
        public void LocalizeMessage_GpuTemperature_PreservesValueAndUsesChinesePeriod(string canonical, string value, bool advice)
        {
            var localized = AlertDisplay.LocalizeMessage(canonical);

            localized.Should().Contain(value);
            localized.Should().Contain("GPU 温度为");
            localized.Should().NotContain("°C.");
            localized.Should().EndWith("。");
            advice.Should().Be(localized.Contains("建议改善散热"));
        }

        [Fact]
        public void LocalizeMessage_Power_PreservesWattsValue()
        {
            var localized = AlertDisplay.LocalizeMessage("System is drawing 31.8W. Consider power management settings.");

            localized.Should().Be("系统当前功耗 31.8W。建议检查电源管理设置。");
        }

        [Fact]
        public void LocalizeMessage_Battery_PreservesPercentValue()
        {
            var localized = AlertDisplay.LocalizeMessage("Battery health is at 68.4%. Consider battery calibration.");

            localized.Should().Be("电池健康度为 68.4%。建议进行电池校准。");
        }

        [Fact]
        public void LocalizeMessage_UnknownShape_FallsBackToCanonical()
        {
            const string upstream2026 = "CPU thermal headroom is limited; throttle risk.";

            AlertDisplay.LocalizeMessage(upstream2026).Should().Be(upstream2026);
        }

        [Fact]
        public void Localize_ProjectionCarriesIconAndTimestamp_Unchanged()
        {
            var alert = new SystemAlert
            {
                Icon = "⚠️",
                Title = "Elevated CPU Temperature",
                Message = "CPU temperature is 83.0°C.",
                Timestamp = "21:53:37",
                Severity = AlertSeverity.Warning,
            };

            var display = AlertDisplay.Localize(alert);

            display.Icon.Should().Be("⚠️");
            display.Timestamp.Should().Be("21:53:37");
            HasCjk(display.Title).Should().BeTrue();
            HasCjk(display.Message).Should().BeTrue();
        }

        [Fact]
        public void Localize_UnderEnglishCulture_ShowsCanonicalEnglish()
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

            AlertDisplay.LocalizeTitle("High CPU Temperature").Should().Be("High CPU Temperature");
            AlertDisplay.LocalizeMessage("CPU temperature is 83.0°C.").Should().Be("CPU temperature is 83.0°C.");
        }
    }
}
