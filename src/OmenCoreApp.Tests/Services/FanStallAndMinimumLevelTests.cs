using System;
using System.Collections.Generic;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Models;
using OmenCore.Services;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    /// <summary>
    /// Minimum non-zero fan level on hundreds-of-rpm boards, and the stalled-fan guard.
    /// </summary>
    public class FanStallAndMinimumLevelTests
    {
        [Theory]
        [InlineData(10, 55, 18)]   // 5 (500 rpm) raised to 18 (1800 rpm)
        [InlineData(32, 55, 18)]   // 17 raised to 18
        [InlineData(33, 55, 18)]   // already 18
        [InlineData(50, 55, 27)]   // unchanged
        [InlineData(0, 55, 0)]     // zero stays zero
        [InlineData(1, 55, 0)]     // rounds to zero, stays zero
        [InlineData(10, 100, 10)]  // percentage-scale boards are unchanged
        [InlineData(10, 15, 15)]   // a board whose maximum is below 18 is capped at its maximum
        public void LowLevels_AreRaisedToTheMinimumSpinningLevel(int percent, int maxFanLevel, int expectedLevel)
        {
            WmiFanController.MapFanPercentToWmiLevel(percent, maxFanLevel).Should().Be((byte)expectedLevel);
        }

        [Fact]
        public void FanThatNeverReportedASpeed_DoesNotCountAsStopped()
        {
            var proven = new HashSet<int>();
            FanService.AnyProvenFanStopped(new[] { 0, 0 }, proven).Should().BeFalse();
            FanService.AnyProvenFanStopped(new[] { 0, 0 }, proven).Should().BeFalse();
        }

        [Fact]
        public void FanThatSpunThenReadsZero_CountsAsStopped()
        {
            var proven = new HashSet<int>();
            FanService.AnyProvenFanStopped(new[] { 2400, 0 }, proven).Should().BeFalse();
            FanService.AnyProvenFanStopped(new[] { 0, 0 }, proven).Should().BeTrue();
        }

        [Fact]
        public void FanLevelEstimate_NeverProvesOrStopsAFan()
        {
            // #286 (8C77): the BIOS level read back as ~2000 rpm, then 0 when the BIOS stopped the fans.
            var proven = new HashSet<int>();
            var spinning = new FanTelemetry { Rpm = 2000, RpmSource = RpmSource.Estimated };
            var stopped = new FanTelemetry { Rpm = 0, RpmSource = RpmSource.Unknown };
            FanService.AnyProvenFanStopped(new[] { FanService.StallGuardRpm(spinning) }, proven).Should().BeFalse();
            FanService.AnyProvenFanStopped(new[] { FanService.StallGuardRpm(stopped) }, proven).Should().BeFalse();
            proven.Should().BeEmpty();
        }

        [Fact]
        public void MeasuredTachometer_StillTripsTheStallCheck()
        {
            var proven = new HashSet<int>();
            var spinning = new FanTelemetry { Rpm = 2400, RpmSource = RpmSource.WmiBios };
            var stopped = new FanTelemetry { Rpm = 0, RpmSource = RpmSource.WmiBios };
            FanService.AnyProvenFanStopped(new[] { FanService.StallGuardRpm(spinning) }, proven).Should().BeFalse();
            FanService.AnyProvenFanStopped(new[] { FanService.StallGuardRpm(stopped) }, proven).Should().BeTrue();
        }

        [Fact]
        public void StallIsConfirmedOnlyAfterTheHoldTime()
        {
            var since = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            FanService.FanStallConfirmed(DateTime.MinValue, since).Should().BeFalse();
            FanService.FanStallConfirmed(since, since.AddSeconds(FanService.FanStallConfirmSeconds - 1)).Should().BeFalse();
            FanService.FanStallConfirmed(since, since.AddSeconds(FanService.FanStallConfirmSeconds)).Should().BeTrue();
        }

        [Theory]
        [InlineData(true, 80, true)]
        [InlineData(true, 74, false)]   // a fan stopped while cool is normal
        [InlineData(false, 90, false)]  // no stall, the normal thresholds handle it
        public void GuardTripsOnlyWhenStalledAndWarm(bool stallConfirmed, double maxTemp, bool expected)
        {
            FanService.ShouldTripFanStallGuard(stallConfirmed, maxTemp).Should().Be(expected);
        }
    }
}
