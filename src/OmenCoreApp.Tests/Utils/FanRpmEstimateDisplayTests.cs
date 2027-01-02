using System.Globalization;
using FluentAssertions;
using OmenCore.Models;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// Fan speed text in the UI. A board without a tachometer (8F1C) answers with the commanded
    /// level times 100, and every surface that shows a speed has to say when the figure is an
    /// estimate: fan page rows, the dashboard summary, the tray tooltip and the unit line under
    /// the General tab's fan figures.
    /// </summary>
    public class FanRpmEstimateDisplayTests
    {
        private static FanTelemetry Fan(int rpm, RpmSource source, TelemetryDataState state = TelemetryDataState.Valid) =>
            new() { SpeedRpm = rpm, RpmSource = source, RpmState = state };

        [Fact]
        public void FanRpmText_LabelsAnEstimate_AndLeavesAMeasurementPlain()
        {
            FanRpmEstimateDisplay.FanRpmText(Fan(2000, RpmSource.Estimated)).Should().Be("~2000 RPM (estimated)");
            FanRpmEstimateDisplay.FanRpmText(Fan(2000, RpmSource.HardwareMonitor)).Should().Be("2000 RPM");
            FanRpmEstimateDisplay.FanRpmText(Fan(0, RpmSource.WmiBios)).Should().Be("0 RPM");
            FanRpmEstimateDisplay.FanRpmText(Fan(0, RpmSource.Unknown, TelemetryDataState.Unavailable))
                .Should().Be("RPM unavailable (fan responding)");
            FanRpmEstimateDisplay.FanRpmText(null).Should().BeEmpty();
        }

        [Fact]
        public void FanRpmCaption_FollowsTheSource()
        {
            FanRpmEstimateDisplay.FanRpmCaption(false).Should().Be("RPM");
            FanRpmEstimateDisplay.FanRpmCaption(true).Should().Be("RPM (estimated)");
        }

        [Fact]
        public void TrayFanLine_UsesTheEstimateWording_WhenEitherSpeedIsAnEstimate()
        {
            FanRpmEstimateDisplay.TrayFanLine(2000, 0, false).Should().Be("Fan: 2000 RPM");
            FanRpmEstimateDisplay.TrayFanLine(2000, 0, true).Should().Be("Fan: 2000 RPM (estimated)");
            FanRpmEstimateDisplay.TrayFanLine(2000, 3000, false).Should().Be("CPU Fan: 2000 · GPU Fan: 3000 RPM");
            FanRpmEstimateDisplay.TrayFanLine(2000, 3000, true).Should().Be("CPU Fan: 2000 · GPU Fan: 3000 RPM (estimated)");
            FanRpmEstimateDisplay.TrayFanLine(0, 0, true).Should().Be("Fan: —", "no speed, nothing to label");
        }

        [Fact]
        public void FanRpmTextDisplayConverter_MapsAFanTelemetryRow()
        {
            var converter = new FanRpmTextDisplayConverter();
            object?[] noArguments = { null, null };
            converter.Convert(Fan(5000, RpmSource.Estimated), typeof(string), noArguments[0]!, CultureInfo.InvariantCulture)
                .Should().Be("~5000 RPM (estimated)");
            converter.Convert(noArguments[1]!, typeof(string), noArguments[0]!, CultureInfo.InvariantCulture)
                .Should().Be(string.Empty);
        }
    }
}
