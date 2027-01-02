using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using OmenCore.Services;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    public class FanCalibrationStorageServiceTests
    {
        [Theory]
        [InlineData("HP OMEN 16-n0xxx", "hp_omen_16_n0xxx")]
        [InlineData("OMEN by HP Gaming Laptop 16-n0xxx", "omen_by_hp_gaming_laptop_16_n0xxx")]
        [InlineData("HP.OMEN(16)", "hpomen16")]
        [InlineData("", "")]
        public void NormalizeModelId_ProducesStableStorageKey(string input, string expected)
        {
            FanCalibrationStorageService.NormalizeModelId(input)
                .Should().Be(expected);
        }

        [Fact]
        public async Task CalibratingTheSecondFan_KeepsTheFirst_AndClearRemovesBoth()
        {
            var path = Path.Combine(Path.GetTempPath(), "OmenCoreTests", Guid.NewGuid().ToString(), "fan-calibration.json");
            using var logging = new LoggingService();
            FanModelCalibration Measured(FanCalibrationStorageService service, int fan, int rpm) =>
                service.CreateCalibrationFromResults("m", new List<FanCalibrationResult>
                {
                    new()
                    {
                        FanIndex = fan,
                        FanName = $"Fan {fan}",
                        CalibrationPoints = new List<FanCalibrationPoint>
                        {
                            new() { RequestedPercent = 50, MeasuredRpm = rpm, VerificationPassed = true }
                        }
                    }
                });

            var storage = new FanCalibrationStorageService(logging, path);
            await storage.StoreCalibrationAsync("m", Measured(storage, fan: 1, rpm: 2100));
            await storage.StoreCalibrationAsync("m", Measured(storage, fan: 0, rpm: 2500));

            var reloaded = new FanCalibrationStorageService(logging, path);
            reloaded.GetCalibration("m")!.FanCalibrations.Select(f => f.FanIndex).Should().Equal(0, 1);
            reloaded.GetCalibration("m")!.FanCalibrations[1].CalibrationPoints.Single().MeasuredRpm.Should().Be(2100);

            await reloaded.RemoveCalibrationAsync("m");
            new FanCalibrationStorageService(logging, path).HasCalibration("m").Should().BeFalse();
        }
    }
}
