using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Services;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    /// <summary>
    /// A CPU temperature that stays frozen through a load change cannot raise a fan curve or reach
    /// the thermal protection thresholds (#274, 88D2). While it is the value in use, curves hold a floor.
    /// </summary>
    public class StaleCpuTemperatureFloorTests
    {
        [Fact]
        public void FrozenWmiReading_InUse_IsStale()
        {
            WmiBiosMonitor.IsServedCpuTempFrozen(true, "WMI BIOS").Should().BeTrue();
        }

        [Theory]
        [InlineData("LHM Fallback")]
        [InlineData("LHM Worker Override")]
        public void FrozenWmiReading_ReplacedByWorkerSensor_IsNotStale(string authority)
        {
            WmiBiosMonitor.IsServedCpuTempFrozen(true, authority).Should().BeFalse();
        }

        [Theory]
        [InlineData(100, 31, true)]
        [InlineData(100, 10, false)] // the worker answered a moment ago
        [InlineData(1, 31, false)]   // slow polling: the worker has not been asked yet
        [InlineData(0, 31, false)]
        public void NoSourceAnswering_IsStale_OnlyAfterTheWorkerHadItsTurn(int emptyPolls, int secondsSinceAnswer, bool stale)
        {
            var now = new System.DateTime(2027, 1, 2, 12, 0, 0, System.DateTimeKind.Utc);
            WmiBiosMonitor.IsCpuTempUnanswered(emptyPolls, now.AddSeconds(-secondsSinceAnswer), now).Should().Be(stale);
        }

        [Fact]
        public void LiveReading_IsNotStale()
        {
            WmiBiosMonitor.IsServedCpuTempFrozen(false, "WMI BIOS").Should().BeFalse();
        }

        [Fact]
        public void StaleTemperature_RaisesALowCurveToTheFloor()
        {
            FanService.ApplyStaleCpuTemperatureFloor(25, cpuTemperatureStale: true, thermalProtectionEnabled: true)
                .Should().Be(FanService.StaleCpuTemperatureFanFloorPercent);
        }

        [Fact]
        public void StaleTemperature_LeavesAHigherCurveAlone()
        {
            FanService.ApplyStaleCpuTemperatureFloor(85, cpuTemperatureStale: true, thermalProtectionEnabled: true)
                .Should().Be(85);
        }

        [Fact]
        public void LiveTemperature_LeavesTheCurveAlone()
        {
            FanService.ApplyStaleCpuTemperatureFloor(25, cpuTemperatureStale: false, thermalProtectionEnabled: true)
                .Should().Be(25);
        }

        [Fact]
        public void ThermalProtectionOff_LeavesTheCurveAlone()
        {
            // Turning thermal protection off promises that fans are never overridden automatically.
            FanService.ApplyStaleCpuTemperatureFloor(25, cpuTemperatureStale: true, thermalProtectionEnabled: false)
                .Should().Be(25);
        }
    }
}
