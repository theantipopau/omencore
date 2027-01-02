using System.Collections.Generic;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    /// <summary>
    /// R49: an Auto/BIOS handoff that the controller did not confirm must not move the
    /// UI-visible fan mode to Auto. The previous mode is what the hardware still has.
    /// </summary>
    public class FanAutoHandoffTests
    {
        [Fact]
        public void ApplyAutoMode_WhenControllerRejects_KeepsPreviousMode()
        {
            var controller = new SwitchableFanController { AutoResult = false };
            using var service = CreateService(controller);

            service.ApplyQuietMode();
            service.GetCurrentFanMode().Should().Be("Quiet");

            var applied = service.ApplyAutoMode();

            applied.Should().BeFalse();
            service.GetCurrentFanMode().Should().Be("Quiet", "a rejected Auto handoff must not be reported as the active mode");
        }

        [Fact]
        public void ApplyAutoMode_WhenControllerConfirms_SetsAuto()
        {
            var controller = new SwitchableFanController { AutoResult = true };
            using var service = CreateService(controller);

            var applied = service.ApplyAutoMode();

            applied.Should().BeTrue();
            service.GetCurrentFanMode().Should().Be("Auto");
        }

        [Fact]
        public void RestoreAutoControl_WhenControllerRejects_KeepsPreviousMode()
        {
            var controller = new SwitchableFanController { RestoreResult = false };
            using var service = CreateService(controller);

            service.ApplyQuietMode();
            service.RestoreAutoControl();

            service.GetCurrentFanMode().Should().Be("Quiet", "a rejected restore must not claim BIOS auto control");
        }

        [Fact]
        public void ResetEcToDefaults_WhenControllerRejects_KeepsPreviousMode()
        {
            var controller = new SwitchableFanController { ResetResult = false };
            using var service = CreateService(controller);

            service.ApplyQuietMode();
            service.ResetEcToDefaults().Should().BeFalse();

            service.GetCurrentFanMode().Should().Be("Quiet", "a failed EC reset must not be reported as Auto");
        }

        [Fact]
        public void RestoreOemAutoControl_WhenBothStepsReject_KeepsPreviousMode()
        {
            var controller = new SwitchableFanController { RestoreResult = false, ResetResult = false };
            using var service = CreateService(controller);

            service.ApplyQuietMode();
            service.RestoreOemAutoControl().Should().BeFalse();

            service.GetCurrentFanMode().Should().Be("Quiet", "an unconfirmed OEM auto restore must not be reported as Auto");
        }

        private static FanService CreateService(SwitchableFanController controller)
        {
            var logging = new LoggingService();
            logging.Initialize();
            var notificationService = new NotificationService(logging);
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var capabilities = new DeviceCapabilities
            {
                Chassis = ChassisType.Notebook,
                ModelFamily = OmenModelFamily.OMEN16,
                ModelConfig = new ModelCapabilities
                {
                    Family = OmenModelFamily.OMEN16,
                    SupportsFanCurves = false
                }
            };

            return new FanService(
                controller,
                thermalProvider,
                logging,
                notificationService,
                1000,
                new ResumeRecoveryDiagnosticsService(),
                capabilities: capabilities);
        }

        private sealed class SwitchableFanController : IFanController
        {
            public bool AutoResult { get; set; }
            public bool RestoreResult { get; set; }
            public bool ResetResult { get; set; } = true;
            public bool IsAvailable => true;
            public string Status => "Available";
            public string Backend => "Test";

            public bool ApplyPreset(FanPreset preset) => true;
            public bool ApplyCustomCurve(IEnumerable<FanCurvePoint> curve) => true;
            public bool SetFanSpeed(int percent) => true;
            public bool SetFanSpeeds(int cpuPercent, int gpuPercent) => true;
            public bool SetMaxFanSpeed(bool enabled) => true;
            public bool SetPerformanceMode(string modeName) => true;
            public bool RestoreAutoControl() => RestoreResult;
            public IEnumerable<FanTelemetry> ReadFanSpeeds() => new[] { new FanTelemetry { Name = "CPU Fan", SpeedRpm = 2200, DutyCyclePercent = 35 } };
            public bool ApplyMaxCooling() => true;
            public bool ApplyAutoMode() => AutoResult;
            public bool ApplyQuietMode() => true;
            public bool ResetEcToDefaults() => ResetResult;
            public bool VerifyMaxApplied(out string details) { details = "test"; return true; }
            public bool ApplyThrottlingMitigation() => true;
            public void Dispose() { }
        }
    }
}
