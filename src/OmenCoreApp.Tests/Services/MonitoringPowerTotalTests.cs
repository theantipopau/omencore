using FluentAssertions;
using OmenCore.Models;
using OmenCore.Services;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    /// <summary>GitHub #177: the dashboard tile and the history chart share one measured power total.</summary>
    public class MonitoringPowerTotalTests
    {
        [Fact]
        public void PowerTotal_IsMeasuredCpuPlusGpu_WithNoEstimatedBaseline()
        {
            var sample = new MonitoringSample
            {
                CpuPowerWatts = 20, GpuPowerWatts = 18, CpuLoadPercent = 50, GpuLoadPercent = 50,
                RamUsageGb = 12, RamTotalGb = 32
            };
            HardwareMonitoringService.CalculateMeasuredPowerConsumption(sample).Should().Be(38);
        }

        [Fact]
        public void PowerTotal_IsZeroWithoutSensors_NotALoadGuess()
        {
            var sample = new MonitoringSample { CpuLoadPercent = 80, GpuLoadPercent = 80 };
            HardwareMonitoringService.CalculateMeasuredPowerConsumption(sample).Should().Be(0);
        }
    }
}
