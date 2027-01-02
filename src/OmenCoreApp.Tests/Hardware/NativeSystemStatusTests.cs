using System;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Hardware
{
    public class NativeSystemStatusTests
    {
        [Fact]
        public void Memory_And_Clock_ComeFromWindows()
        {
            var memory = NativeSystemStatus.GetMemory();
            memory.Should().NotBeNull();
            memory!.Value.UsedGb.Should().BeInRange(0.1, memory.Value.TotalGb);
            NativeSystemStatus.GetCpuClockMhz().Should().BeInRange(100, 10_000);
        }

        [Fact]
        public void CpuLoad_IsTheBusyShareSinceTheLastRead()
        {
            var meter = new CpuLoadMeter();
            meter.Update(idle: 1000, total: 2000).Should().BeNull("one reading has nothing to compare with");
            meter.Update(idle: 1750, total: 3000).Should().Be(25);
            meter.Update(idle: 1750, total: 3000).Should().Be(25, "no time passed");
        }

        [Theory]
        [InlineData(true, true, -45_000, 45.0)]
        [InlineData(true, false, 30_000, 0.0)] // charging
        [InlineData(true, true, int.MinValue, null)] // unknown
        [InlineData(false, false, 0, null)]
        public void BatteryDrain_IsReadFromTheSignedRate(bool present, bool discharging, int rate, double? expected) =>
            NativeSystemStatus.DischargeWatts(present, discharging, rate).Should().Be(expected);

        [Fact]
        public void FailedSensor_IsTriedAgain_WithGrowingPauses_AndRecovers()
        {
            var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            var retry = new SensorRetry();
            retry.IsDue(now).Should().BeTrue();

            retry.Failed(now).Should().BeTrue("the first failure is logged");
            retry.IsDue(now.AddSeconds(9)).Should().BeFalse();
            retry.IsDue(now.AddSeconds(10)).Should().BeTrue();

            for (var i = 0; i < 50; i++) retry.Failed(now).Should().BeFalse();
            retry.IsDue(now + SensorRetry.LongestDelay).Should().BeTrue("a sensor is never given up for the session");

            retry.Succeeded();
            retry.IsDue(now).Should().BeTrue();
        }

        [Theory]
        [InlineData(0, WorkerPollPacing.ActiveDelayMs)]
        [InlineData(20, WorkerPollPacing.IdleDelayMs)]
        [InlineData(61, WorkerPollPacing.AsleepDelayMs)]
        public void Worker_ReadsLessOften_TheLongerNobodyAsks(int idleSeconds, int expectedMs)
        {
            WorkerPollPacing.DelayMs(TimeSpan.FromSeconds(idleSeconds)).Should().Be(expectedMs);
            WorkerPollPacing.RefreshWait.TotalMilliseconds.Should().BeLessThan(LibreHardwareMonitorImpl.WorkerSampleWaitMs);
        }
    }
}
