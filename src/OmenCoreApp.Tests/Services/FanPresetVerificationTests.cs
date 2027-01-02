using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    [Collection("Config Isolation")]
    public class FanPresetVerificationTests
    {
        public FanPresetVerificationTests()
        {
            var tmp = Path.Combine(Path.GetTempPath(), "OmenCoreTests", Guid.NewGuid().ToString());
            Directory.CreateDirectory(tmp);
            Environment.SetEnvironmentVariable("OMENCORE_CONFIG_DIR", tmp);
        }

        private class NoEffectController : OmenCore.Hardware.IFanController
        {
            public bool IsAvailable => true;
            public string Status => "Test";
            public string Backend { get; set; } = "Test";
            public bool IsHoldActive { get; set; }
            public List<FanPreset> AppliedPresets { get; } = new();
            public int ApplyMaxCoolingCount { get; private set; }
            public int RestoreAutoControlCount { get; private set; }
            public DateTime? LastMaxModeExternalResetUtc { get; set; }
            public string LastMaxModeExternalResetDetails { get; set; } = "No external Max-mode reset detected.";

            public bool ApplyPreset(FanPreset preset)
            {
                AppliedPresets.Add(preset);
                return true; // pretend controller accepted the command but has no effect
            }

            public bool ApplyCustomCurve(IEnumerable<FanCurvePoint> curve) => true;
            public bool SetFanSpeed(int percent) => true;
            public bool SetFanSpeeds(int cpuPercent, int gpuPercent) => true;
            public bool SetMaxFanSpeed(bool enabled) => true;
            public bool SetPerformanceMode(string modeName) => true;
            public bool RestoreAutoControl()
            {
                RestoreAutoControlCount++;
                if (RestoreAutoControlThrows) throw new InvalidOperationException("hand-off threw");
                return RestoreAutoControlResult;
            }
            public bool RestoreAutoControlResult { get; set; } = true;
            public bool RestoreAutoControlThrows { get; set; }
            public virtual IEnumerable<FanTelemetry> ReadFanSpeeds() => new[] { new FanTelemetry { Name = "CPU Fan", SpeedRpm = 1000, DutyCyclePercent = 40 } };
            public bool ApplyMaxCoolingResult { get; set; } = true;
            public bool ApplyMaxCoolingThrows { get; set; }
            public bool ApplyMaxCooling()
            {
                ApplyMaxCoolingCount++;
                if (ApplyMaxCoolingThrows) throw new InvalidOperationException("recovery apply threw");
                return ApplyMaxCoolingResult;
            }
            public bool ApplyAutoMode() => true;
            public bool ApplyQuietMode() => true;
            public bool ResetEcToDefaults() => true;
            public bool ApplyThrottlingMitigation() => true;
            public void Dispose() { }
            public virtual bool VerifyMaxApplied(out string details) { details = "not supported"; return false; }
        }

        private class ReactiveController : NoEffectController
        {
            private int _stage = 0;
            public override IEnumerable<FanTelemetry> ReadFanSpeeds()
            {
                // first call: baseline 1000rpm, subsequent calls: 3500rpm to simulate success
                if (_stage++ == 0)
                    return new[] { new FanTelemetry { Name = "CPU Fan", SpeedRpm = 1000, DutyCyclePercent = 40 } };
                return new[] { new FanTelemetry { Name = "CPU Fan", SpeedRpm = 3500, DutyCyclePercent = 85 } };
            }

            // When preset.Mode == FanMode.Max, FanService routes through VerifyMaxApplied.
            // The base NoEffectController returns false; override here to simulate success.
            public override bool VerifyMaxApplied(out string details)
            {
                details = "ReactiveController: simulated max verification ok";
                return true;
            }
        }

        [Fact]
        public void ApplyPreset_PerformanceWithoutCurve_SucceedsWithoutRollback()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var presetA = new FanPreset { Name = "Balanced", Mode = FanMode.Performance };
            var presetB = new FanPreset { Name = "Turbo", Mode = FanMode.Performance };

            // Apply initial preset
            fanService.ApplyPreset(presetA).Should().BeTrue();
            fanService.ActivePresetName.Should().Be(presetA.Name);

            // Performance-mode preset without a curve should not be rejected just because
            // immediate RPM telemetry did not change.
            fanService.ApplyPreset(presetB).Should().BeTrue();

            fanService.ActivePresetName.Should().Be(presetB.Name);
            fanService.GetCurrentFanMode().Should().Be("Performance");

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_UnsupportedNoCurvePreset_RollsBackToPreviousPreset()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var presetA = new FanPreset { Name = "Balanced", Mode = FanMode.Performance };
            var presetB = new FanPreset { Name = "UnknownManualNoCurve", Mode = FanMode.Manual };

            fanService.ApplyPreset(presetA).Should().BeTrue();
            fanService.ApplyPreset(presetB).Should().BeFalse();

            fanService.ActivePresetName.Should().Be(presetA.Name);

            // Controller should have seen both the attempted preset and the rollback to previous preset
            controller.AppliedPresets.Count.Should().BeGreaterThanOrEqualTo(2);
            controller.AppliedPresets[^1].Name.Should().Be(presetA.Name);

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_MaxVerificationStale_KeepsMaxRequestedInsteadOfRollingBack()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var presetA = new FanPreset { Name = "Balanced", Mode = FanMode.Performance };
            var presetB = new FanPreset { Name = "Max", Mode = FanMode.Max };

            fanService.ApplyPreset(presetA).Should().BeTrue();
            fanService.ApplyPreset(presetB).Should().BeTrue("Max readback can lag behind successful SetFanMax on some firmware");

            fanService.ActivePresetName.Should().Be(presetB.Name);
            fanService.GetCurrentFanMode().Should().Be("Max");
            controller.ApplyMaxCoolingCount.Should().Be(1);

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_AutoWithCurvePayload_DoesNotRestoreBiosDefaults()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var preset = new FanPreset
            {
                Name = "Auto",
                Mode = FanMode.Auto,
                Curve = new List<FanCurvePoint>
                {
                    new FanCurvePoint { TemperatureC = 45, FanPercent = 30 },
                    new FanCurvePoint { TemperatureC = 80, FanPercent = 70 }
                }
            };

            fanService.ApplyPreset(preset).Should().BeTrue();

            controller.AppliedPresets.Should().ContainSingle(p => p.Name == "Auto");
            controller.RestoreAutoControlCount.Should().Be(0,
                "Auto presets with explicit curve payloads are already applied by the controller and must not drop the active thermal policy back to BIOS defaults");
            fanService.ActivePresetName.Should().Be("Auto");
            fanService.GetCurrentFanMode().Should().Be("Auto");
            fanService.IsCurveActive.Should().BeTrue(
                "explicit Auto curve payloads need a clear fan owner so fans can ramp down as the curve target drops");

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_ManualCurve_KeepsPresetNameButPublishesCanonicalCustomMode()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var preset = new FanPreset
            {
                Name = "Field curve",
                Mode = FanMode.Manual,
                Curve = new List<FanCurvePoint>
                {
                    new FanCurvePoint { TemperatureC = 40, FanPercent = 30 },
                    new FanCurvePoint { TemperatureC = 82, FanPercent = 78 }
                }
            };

            fanService.ApplyPreset(preset).Should().BeTrue();

            fanService.ActivePresetName.Should().Be("Field curve");
            fanService.GetCurrentFanMode().Should().Be("Custom",
                "manual/saved curves need a stable runtime fan mode even when the preset keeps its own display name");

            logging.Dispose();
        }

        [Fact]
        public void ApplyCustomCurve_PublishesCustomRuntimeModeWithoutSyntheticPresetName()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            fanService.ApplyCustomCurve(new[]
            {
                new FanCurvePoint { TemperatureC = 40, FanPercent = 32 },
                new FanCurvePoint { TemperatureC = 85, FanPercent = 80 }
            });

            fanService.ActivePresetName.Should().BeNull();
            fanService.GetCurrentFanMode().Should().Be("Custom");
            fanService.IsCurveActive.Should().BeTrue();

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_VerificationSucceeds_LeavesNewPresetActive()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new ReactiveController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var presetA = new FanPreset { Name = "Balanced", Mode = FanMode.Performance };
            var presetB = new FanPreset { Name = "Turbo", Mode = FanMode.Max };

            // Apply initial preset
            fanService.ApplyPreset(presetA);
            fanService.ActivePresetName.Should().Be(presetA.Name);

            // Apply presetB — controller will show reactive change on read => verification succeeds
            fanService.ApplyPreset(presetB);

            // New preset should remain active
            fanService.ActivePresetName.Should().Be(presetB.Name);

            logging.Dispose();
        }

        [Fact]
        public void CommandHistory_RecordsPresetApplyAndDiagnosticReport()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new ReactiveController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            controller.LastMaxModeExternalResetUtc = new DateTime(2026, 5, 1, 8, 9, 54, DateTimeKind.Utc);
            controller.LastMaxModeExternalResetDetails = "Max telemetry dropped while Max mode was active; firmware reset suspected.";

            var preset = new FanPreset { Name = "Max", Mode = FanMode.Max };

            fanService.ApplyPreset(preset).Should().BeTrue();

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyPreset.Controller" && entry.Target == "Max" && entry.Success);
            history.Should().Contain(entry => entry.Command == "ApplyPreset.Verify" && entry.Target == "Max" && entry.Success);
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling" && entry.Target == "Max" && entry.Success);

            var report = fanService.GetFanCommandHistoryReport();
            report.Should().Contain("Fan Command History");
            report.Should().Contain("ApplyPreset.Controller");
            report.Should().Contain("backend=Test");
            report.Should().Contain("Last Max external reset: 2026-05-01T08:09:54.0000000Z");
            report.Should().Contain("firmware reset suspected");

            logging.Dispose();
        }

        [Fact]
        public void CommandHistory_IsBoundedToMostRecentEntries()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new ReactiveController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            for (var i = 0; i < 95; i++)
            {
                fanService.ForceSetFanSpeed(i % 101);
            }

            var history = fanService.GetCommandHistorySnapshot();

            history.Should().HaveCount(80);
            history.First().Target.Should().Be("15%");
            history.Last().Target.Should().Be("94%");
            history.Should().OnlyContain(entry => entry.Command == "ForceSetFanSpeed");

            logging.Dispose();
        }

        [Fact]
        public void IsCurveOrHoldActive_True_WhenControllerHoldIsActiveWithoutCurve()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { IsHoldActive = true };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            fanService.IsCurveActive.Should().BeFalse();
            fanService.IsHoldActive.Should().BeTrue();
            fanService.IsCurveOrHoldActive.Should().BeTrue();

            logging.Dispose();
        }

        [Fact]
        public void IsCurveOrHoldActive_False_WhenNoCurveAndNoHold()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { IsHoldActive = false };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            fanService.IsCurveActive.Should().BeFalse();
            fanService.IsHoldActive.Should().BeFalse();
            fanService.IsCurveOrHoldActive.Should().BeFalse();

            logging.Dispose();
        }

        [Fact]
        public void CommandHistory_RecordsHoldStateTransition_WhenHoldFlagChangesBetweenCommands()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { IsHoldActive = false };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            fanService.ForceSetFanSpeed(40);
            controller.IsHoldActive = true;
            fanService.ForceSetFanSpeed(41);

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "HoldStateTransition" && entry.Target == "Active");

            var report = fanService.GetFanCommandHistoryReport();
            report.Should().Contain("HoldStateTransition");
            report.Should().Contain("curveOrHold=");

            logging.Dispose();
        }

        [Fact]
        public void CommandHistory_RecordsCapabilityGatesAndTelemetrySnapshot()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var capabilities = new OmenCore.Hardware.DeviceCapabilities
            {
                ProductId = "878C",
                ModelName = "OMEN Laptop 15-ek0xxx",
                Chassis = OmenCore.Hardware.ChassisType.Laptop,
                ModelFamily = OmenCore.Hardware.OmenModelFamily.Legacy,
                IsKnownModel = true,
                ModelConfig = OmenCore.Hardware.ModelCapabilityDatabase.GetCapabilities("878C")
            };
            var fanService = new FanService(
                controller,
                thermalProvider,
                logging,
                notificationService,
                1000,
                new ResumeRecoveryDiagnosticsService(),
                capabilities: capabilities);

            try
            {
                var telemetryField = typeof(FanService).GetField(
                    "_fanTelemetry",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var telemetry = telemetryField!.GetValue(fanService)
                    .Should().BeAssignableTo<System.Collections.ObjectModel.ObservableCollection<FanTelemetry>>()
                    .Subject;
                telemetry.Add(new FanTelemetry
                {
                    Name = "CPU Fan",
                    SpeedRpm = 1000,
                    DutyCyclePercent = 40,
                    RpmState = TelemetryDataState.Valid,
                    RpmSource = RpmSource.WmiBios
                });

                fanService.ForceSetFanSpeed(55);

                var entry = fanService.GetCommandHistorySnapshot()
                    .Last(e => e.Command == "ForceSetFanSpeed");

                entry.ProductId.Should().Be("878C");
                entry.ModelName.Should().Be("OMEN Laptop 15-ek0xxx");
                entry.FanWritesAvailable.Should().BeTrue();
                entry.FanCurvesAvailable.Should().BeTrue();
                entry.ManualFanControlAvailable.Should().BeTrue();
                entry.DesktopFanWritesBlocked.Should().BeFalse();
                entry.TelemetrySummary.Should().Contain("CPU Fan");
                entry.TelemetrySummary.Should().Contain("1000 RPM");
                entry.TelemetrySummary.Should().Contain("duty 40%");

                var report = fanService.GetFanCommandHistoryReport();
                report.Should().Contain("model=OMEN Laptop 15-ek0xxx (878C)");
                report.Should().Contain("writes=True; curves=True; manual=True; desktopBlocked=False");
                report.Should().Contain("readback=CPU Fan: 1000 RPM, duty 40%");
            }
            finally
            {
                fanService.Dispose();
                logging.Dispose();
            }
        }

        [Fact]
        public void FanActivityStateChanged_Fires_WhenCustomCurveStartsAndStops()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { IsHoldActive = false };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var states = new List<bool>();
            fanService.FanActivityStateChanged += (_, active) => states.Add(active);

            fanService.ApplyCustomCurve(new[]
            {
                new FanCurvePoint { TemperatureC = 30, FanPercent = 30 },
                new FanCurvePoint { TemperatureC = 80, FanPercent = 70 }
            });
            fanService.DisableCurve();

            states.Should().ContainInOrder(true, false);
            logging.Dispose();
        }

        [Fact]
        public void FanActivityStateChanged_Fires_WhenBackendHoldChangesBetweenCommands()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { IsHoldActive = false };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var states = new List<bool>();
            fanService.FanActivityStateChanged += (_, active) => states.Add(active);

            fanService.ForceSetFanSpeed(40);
            controller.IsHoldActive = true;
            fanService.ForceSetFanSpeed(41);
            controller.IsHoldActive = false;
            fanService.ForceSetFanSpeed(42);

            states.Should().ContainInOrder(false, true, false);
            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_IdempotentSkip_WhenAlreadyInMaxMode()
        {
            // OmenMon-Reborn parity: duplicate direct Max requests should skip writes
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var maxPreset = new FanPreset { Name = "Max", Mode = FanMode.Max };

            // First apply: should write
            fanService.ApplyPreset(maxPreset);
            int callCountAfterFirst = controller.ApplyMaxCoolingCount;
            callCountAfterFirst.Should().Be(1, "first preset apply should invoke ApplyMaxCooling");

            // Second direct call without forceApply: should skip write (idempotent)
            fanService.ApplyMaxCooling();
            int callCountAfterSecond = controller.ApplyMaxCoolingCount;
            callCountAfterSecond.Should().Be(1, "direct ApplyMaxCooling() when already in Max should be skipped");

            // History should record the skip
            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling" && entry.Target == "Max" && entry.Success && entry.Details.Contains("write skipped"));

            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_Max_WhenTheServiceMaxApplyIsNotConfirmed_KeepsThePreviousMode()
        {
            // A Max preset applies through the controller first; FanService then applies Max
            // once more (the WMI path writes Max again and verifies it, and a refusal rolls the
            // controller's Max state back). That second result used to be dropped, so ApplyPreset
            // still returned true and reported Max against the rolled-back hardware state.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS", ApplyMaxCoolingResult = false };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.GetCurrentFanMode().Should().Be("Auto");
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            var applied = fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max });

            applied.Should().BeFalse("the service Max apply was refused");
            fanService.GetCurrentFanMode().Should().Be("Auto", "the previous mode is kept instead of claiming Max");
            fanService.ActivePresetName.Should().BeNull("the Max preset is not left selected as the active one");
            published.Should().BeEmpty("a refused Max must not raise PresetApplied(Max): the UI and logs would select Max before the rollback");
            controller.RestoreAutoControlCount.Should().Be(1, "the rollback hands the hardware back to BIOS auto when there was no previous preset");
            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_Max_RaisesPresetAppliedOnce()
        {
            // The Max branch applies Max through the controller, then ApplyMaxCooling applies it
            // once more: that inner apply must not raise PresetApplied as well or the UI
            // subscribers run their sync and log refresh twice for one click.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var published = new List<string>();
            var activePresetAtEvent = new List<string?>();
            fanService.PresetApplied += (_, e) =>
            {
                published.Add(e.PresetName);
                activePresetAtEvent.Add(fanService.ActivePresetName);
            };

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max }).Should().BeTrue();

            published.Should().ContainSingle().Which.Should().Be("Max");
            activePresetAtEvent.Should().Equal(new[] { "Max" },
                "the event must be raised after _activePreset is set to Max so subscribers see the applied preset");
            logging.Dispose();
        }

        [Fact]
        public void ApplyPreset_Max_WhenTheServiceMaxApplyIsNotConfirmed_RestoresThePreviousCurve()
        {
            // A curve was running before the Max attempt: ApplyMaxCooling disables the curve
            // engine first, so the refused Max must bring the engine, the preset and the
            // hardware back instead of leaving an active curve stopped.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS" };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var curvePreset = new FanPreset
            {
                Name = "Field curve",
                Mode = FanMode.Manual,
                Curve =
                {
                    new FanCurvePoint { TemperatureC = 40, FanPercent = 30 },
                    new FanCurvePoint { TemperatureC = 80, FanPercent = 80 }
                }
            };
            fanService.ApplyPreset(curvePreset).Should().BeTrue();
            fanService.IsCurveActive.Should().BeTrue();
            fanService.ActivePresetName.Should().Be("Field curve");

            // The Max attempt passes the controller step, then the service Max apply is refused.
            controller.ApplyMaxCoolingResult = false;
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max }).Should().BeFalse();

            fanService.IsCurveActive.Should().BeTrue("the curve engine that Max disabled is running again");
            fanService.ActivePresetName.Should().Be("Field curve", "the previous preset is the active one again");
            fanService.GetCurrentFanMode().Should().Be("Custom");
            published.Should().NotContain("Max", "the refused Max must not be announced");
            controller.AppliedPresets.Last().Name.Should().Be("Field curve", "the rollback re-applies the previous preset to the hardware");
            logging.Dispose();
        }

        [Fact]
        public void DirectQuickFanModes_RaisePresetApplied_ForRuntimeProjectionSync()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var applied = new List<string>();
            fanService.PresetApplied += (_, e) => applied.Add(e.PresetName);

            fanService.ApplyAutoMode();
            fanService.ApplyQuietMode();
            fanService.ApplyMaxCooling();

            applied.Should().ContainInOrder(new[] { "Auto", "Quiet", "Max" },
                "direct quick-mode helpers must notify tray, OSD, dashboard, and General via the same confirmed-state event as preset applies");

            logging.Dispose();
        }

        [Fact]
        public void PresetApplied_WhenSubscriberThrows_StillNotifiesRemainingSubscribers()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            string? delivered = null;

            fanService.PresetApplied += (_, _) => throw new InvalidOperationException("subscriber failed");
            fanService.PresetApplied += (_, e) => delivered = e.PresetName;

            var act = () => fanService.ApplyAutoMode();

            act.Should().NotThrow("subscriber failures must not make a confirmed fan apply look failed");
            delivered.Should().Be("Auto");

            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_SuppressLinkedProfileSync_FlowsThroughToEventArgs()
        {
            // GitHub #181: the Quiet Safety Monitor calls ApplyMaxCooling specifically to keep
            // fans cool while leaving the user's performance profile alone. Assert the
            // suppressLinkedProfileSync parameter actually reaches subscribers via
            // FanPresetAppliedEventArgs.SuppressLinkedProfileSync, since that's the only signal
            // MainViewModel's link-sync has to distinguish this from a normal user-initiated
            // Max Fan request.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var suppressedFlags = new List<bool>();
            fanService.PresetApplied += (_, e) => suppressedFlags.Add(e.SuppressLinkedProfileSync);

            fanService.ApplyMaxCooling(suppressLinkedProfileSync: true);

            suppressedFlags.Should().ContainSingle().Which.Should().BeTrue(
                "a safety-driven Max Cooling apply must mark its PresetApplied event as suppressing linked-profile sync");

            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_DefaultCall_DoesNotSuppressLinkedProfileSync()
        {
            // A normal, user-initiated Max Fan request (button, hotkey, OMEN key) must keep
            // cascading into a linked performance-mode switch exactly as before - only the
            // safety-driven caller opts out.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var suppressedFlags = new List<bool>();
            fanService.PresetApplied += (_, e) => suppressedFlags.Add(e.SuppressLinkedProfileSync);

            fanService.ApplyMaxCooling();

            suppressedFlags.Should().ContainSingle().Which.Should().BeFalse(
                "a normal Max Cooling apply must not suppress linked-profile sync");

            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_ForcedApply_AlwaysWrites()
        {
            // OmenMon-Reborn parity: forced Max apply (from preset) should always write
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            // Manually set Max mode to test forceApply bypass
            var maxPreset = new FanPreset { Name = "Max", Mode = FanMode.Max };
            fanService.ApplyPreset(maxPreset);
            int callCountAfterFirst = controller.ApplyMaxCoolingCount;
            callCountAfterFirst.Should().Be(1);

            // Directly call internal forceApply path to simulate preset re-application
            typeof(FanService)
                .GetMethod("ApplyMaxCooling", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { true, false, true }); // forceApply: true, suppressLinkedProfileSync: false, publishPresetApplied: true

            int callCountAfterForced = controller.ApplyMaxCoolingCount;
            callCountAfterForced.Should().Be(2, "forced ApplyMaxCooling should always write even when already in Max");

            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_PresetPath_UsesForceApply()
        {
            // OmenMon-Reborn parity: preset-driven Max should use forceApply for authority
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            // Apply Max preset once
            var maxPreset = new FanPreset { Name = "Max", Mode = FanMode.Max };
            fanService.ApplyPreset(maxPreset);
            int callCountAfterFirst = controller.ApplyMaxCoolingCount;
            callCountAfterFirst.Should().Be(1);

            // Apply it again: preset path should force-apply, not skip
            fanService.ApplyPreset(maxPreset);
            int callCountAfterSecond = controller.ApplyMaxCoolingCount;
            callCountAfterSecond.Should().Be(2, "preset-driven ApplyMaxCooling should use forceApply and write even when already in Max");

            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_ForcesReapply_WhenDeferredVerificationFails()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var maxPreset = new FanPreset { Name = "Max", Mode = FanMode.Max };
            fanService.ApplyPreset(maxPreset);
            controller.ApplyMaxCoolingCount.Should().Be(1);

            // Invoke private recovery hook directly to validate behavior deterministically.
            typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { "test verification failed" });

            controller.ApplyMaxCoolingCount.Should().Be(2, "recovery should force one re-apply when Max verification fails");

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover" && entry.Success);

            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_WhenTheRecoveryApplyIsNotConfirmed_RecordsAFailure()
        {
            // The deferred verification failed and the forced recovery apply is refused too:
            // the history row must say so (it used to record a success whatever the apply said).
            // WMI backend: the non-WMI defensive SetFanSpeed(100) would otherwise make the
            // apply succeed on its own.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS" };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max });
            published.Clear();
            controller.ApplyMaxCoolingResult = false;

            typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { "test verification failed" });

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover" && !entry.Success,
                "the refused recovery apply is recorded as a failure");
            history.Should().NotContain(entry => entry.Command == "ApplyMaxCooling.Recover" && entry.Success,
                "no success row for the refused recovery apply");
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && entry.Success && entry.Target == "Auto",
                "the failed recovery must report its convergence to BIOS auto");
            fanService.GetCurrentFanMode().Should().Be("Auto",
                "the service must not keep reporting Max after both the Max apply and its recovery were refused");
            fanService.ActivePresetName.Should().Be("Auto",
                "resume reapplies _activePreset, so the stale Max request must not stay there");
            controller.RestoreAutoControlCount.Should().Be(1,
                "convergence hands the fans back to BIOS auto on the controller");
            published.Should().Equal(new[] { "Auto" },
                "subscribers hear about the confirmed Auto mode that replaced the refused Max");
            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_WhenTheConvergenceHandoffIsRefused_KeepsThePreviousMode()
        {
            // Both the forced recovery apply and the BIOS auto hand-off are refused: nobody
            // confirmed a new hardware state, so the service keeps the previously reported mode
            // and records the failed convergence instead of claiming Auto.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS" };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max });
            published.Clear();
            controller.ApplyMaxCoolingResult = false;
            controller.RestoreAutoControlResult = false;

            typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { "test verification failed" });

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover" && !entry.Success);
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && !entry.Success,
                "the refused convergence hand-off is recorded as a failure");
            history.Should().NotContain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && entry.Success);
            controller.RestoreAutoControlCount.Should().Be(1, "the service did attempt the BIOS auto hand-off");
            fanService.GetCurrentFanMode().Should().Be("Max", "the previously reported mode is kept when no hand-off was confirmed");
            fanService.ActivePresetName.Should().Be("Max");
            published.Should().BeEmpty("no confirmed mode change happened, so no PresetApplied is raised");
            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_WhenTheConvergenceHandoffThrows_KeepsThePreviousModeAndRecordsFailure()
        {
            // The forced recovery apply is refused and the following BIOS auto hand-off throws:
            // the catch in ConvergeAfterRefusedMaxRecovery must record the convergence failure
            // and leave the previously reported mode untouched (no unconfirmed Auto claim).
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS" };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max });
            published.Clear();
            controller.ApplyMaxCoolingResult = false;
            controller.RestoreAutoControlThrows = true;

            typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { "test verification failed" });

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover" && !entry.Success);
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && !entry.Success
                && entry.Details != null && entry.Details.Contains("hand-off threw"),
                "the thrown hand-off is recorded as a convergence failure with its message");
            history.Should().NotContain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && entry.Success);
            controller.RestoreAutoControlCount.Should().Be(1, "the service did attempt the BIOS auto hand-off");
            fanService.GetCurrentFanMode().Should().Be("Max", "the previous mode is kept when the hand-off threw");
            fanService.ActivePresetName.Should().Be("Max");
            published.Should().BeEmpty("no confirmed mode change happened, so no PresetApplied is raised");
            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_WhenTheRecoveryApplyThrows_RecordsFailureAndConverges()
        {
            // ApplyMaxCooling(forceApply: true) throwing lands in AttemptMaxPersistenceRecovery's
            // catch: the refused recovery row records the exception, then the convergence still
            // runs and hands the fans back to BIOS auto (the controller may be half-applied).
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController { Backend = "WMI BIOS" };
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            var published = new List<string>();
            fanService.PresetApplied += (_, e) => published.Add(e.PresetName);

            fanService.ApplyPreset(new FanPreset { Name = "Max", Mode = FanMode.Max });
            published.Clear();
            controller.ApplyMaxCoolingThrows = true;

            typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(fanService, new object[] { "test verification failed" });

            var history = fanService.GetCommandHistorySnapshot();
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover" && !entry.Success
                && entry.Details != null && entry.Details.Contains("recovery apply threw"),
                "the exception is recorded on the recovery row");
            history.Should().NotContain(entry => entry.Command == "ApplyMaxCooling.Recover" && entry.Success);
            history.Should().Contain(entry => entry.Command == "ApplyMaxCooling.Recover.Converge" && entry.Success && entry.Target == "Auto",
                "the convergence still runs and reports its BIOS auto hand-off");
            controller.RestoreAutoControlCount.Should().Be(1);
            fanService.GetCurrentFanMode().Should().Be("Auto",
                "after a thrown recovery the service must not keep reporting unconfirmed Max");
            fanService.ActivePresetName.Should().Be("Auto");
            published.Should().Equal(new[] { "Auto" });
            logging.Dispose();
        }

        [Fact]
        public void MaxPersistenceRecovery_RespectsCooldown_ToAvoidWriteChurn()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new NoEffectController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);
            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            var maxPreset = new FanPreset { Name = "Max", Mode = FanMode.Max };
            fanService.ApplyPreset(maxPreset);
            controller.ApplyMaxCoolingCount.Should().Be(1);

            var recoveryMethod = typeof(FanService)
                .GetMethod("AttemptMaxPersistenceRecovery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            recoveryMethod.Invoke(fanService, new object[] { "first failure" });
            recoveryMethod.Invoke(fanService, new object[] { "second failure" });

            controller.ApplyMaxCoolingCount.Should().Be(2,
                "second immediate recovery attempt should be suppressed by cooldown to avoid repeated EC writes");

            logging.Dispose();
        }
    }

    // ---------------------------------------------------------------------------
    // RPM sanity-check regression tests (GitHub #106)
    // ---------------------------------------------------------------------------
    [Collection("Config Isolation")]
    public class RpmSanityCheckTests
    {
        public RpmSanityCheckTests()
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OmenCoreTests", Guid.NewGuid().ToString());
            System.IO.Directory.CreateDirectory(tmp);
            Environment.SetEnvironmentVariable("OMENCORE_CONFIG_DIR", tmp);
        }

        private static FanService MakeFanService(out LoggingService logging)
        {
            logging = new LoggingService();
            logging.Initialize();

            var controller = new StubFanController();
            var thermalProvider = OmenCoreApp.Tests.TestThermals.NoHardware();
            var notificationService = new NotificationService(logging);

            return new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
        }

        private class StubFanController : OmenCore.Hardware.IFanController
        {
            public bool IsAvailable => true;
            public string Status => "Stub";
            public string Backend => "Stub";
            public bool IsHoldActive => false;
            public bool ApplyPreset(FanPreset preset) => true;
            public bool ApplyCustomCurve(IEnumerable<FanCurvePoint> curve) => true;
            public bool SetFanSpeed(int percent) => true;
            public bool SetFanSpeeds(int cpuPercent, int gpuPercent) => true;
            public bool SetMaxFanSpeed(bool enabled) => true;
            public bool SetPerformanceMode(string modeName) => true;
            public bool RestoreAutoControl() => true;
            public IEnumerable<FanTelemetry> ReadFanSpeeds() => Enumerable.Empty<FanTelemetry>();
            public bool ApplyMaxCooling() {  return true; }
            public bool ApplyAutoMode() => true;
            public bool ApplyQuietMode() => true;
            public bool ResetEcToDefaults() => true;
            public bool ApplyThrottlingMitigation() => true;
            public void Dispose() { }
            public bool VerifyMaxApplied(out string details) { details = ""; return true; }
        }

        [Fact]
        public void CheckRpmSanity_DoesNotRaiseEvent_WhenDutyIsZero()
        {
            var fanService = MakeFanService(out var logging);
            bool eventRaised = false;
            fanService.RpmSanityCheckWarning += (_, __) => eventRaised = true;

            // Call many times with zero duty — should never raise
            for (int i = 0; i < 100; i++)
                fanService.CheckRpmSanity(dutyPercent: 0, rpmReading: 0);

            eventRaised.Should().BeFalse("duty=0 means fans are commanded off; zero RPM is expected");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_DoesNotRaiseEvent_WhenRpmIsNonZero()
        {
            var fanService = MakeFanService(out var logging);
            bool eventRaised = false;
            fanService.RpmSanityCheckWarning += (_, __) => eventRaised = true;

            // Active duty with healthy RPM — should never raise
            for (int i = 0; i < 100; i++)
                fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 2500);

            eventRaised.Should().BeFalse("RPM > 0 with duty > 0 is healthy state");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_DoesNotRaiseEvent_BeforeThresholdElapsed()
        {
            var fanService = MakeFanService(out var logging);
            bool eventRaised = false;
            fanService.RpmSanityCheckWarning += (_, __) => eventRaised = true;

            // First call starts the timer
            fanService.CheckRpmSanity(dutyPercent: 50, rpmReading: 0);

            // Immediately check again — not enough time has passed
            fanService.CheckRpmSanity(dutyPercent: 50, rpmReading: 0);

            eventRaised.Should().BeFalse("warning should not fire before 30-second threshold has elapsed");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_RaisesEvent_After30Seconds_Of_ZeroRpmWithActiveDuty()
        {
            var fanService = MakeFanService(out var logging);
            OmenCore.Services.RpmSanityCheckEventArgs? capturedArgs = null;
            fanService.RpmSanityCheckWarning += (_, args) => capturedArgs = args;

            // Start the zero-RPM timer
            fanService.CheckRpmSanity(dutyPercent: 75, rpmReading: 0);

            // Backdate the timer start to simulate 35 seconds having passed
            var field = typeof(FanService).GetField("_zeroRpmWithDutyStartTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field.Should().NotBeNull("_zeroRpmWithDutyStartTime field must exist for time simulation");
            field!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-35));

            // Check again — threshold should be exceeded now
            fanService.CheckRpmSanity(dutyPercent: 75, rpmReading: 0);

            capturedArgs.Should().NotBeNull("warning event must fire after 30-second threshold");
            capturedArgs!.DutyPercent.Should().Be(75);
            capturedArgs.RpmReading.Should().Be(0);
            capturedArgs.DurationAtZero.TotalSeconds.Should().BeGreaterThanOrEqualTo(30);
            capturedArgs.Message.Should().Contain("duty cycle at 75%");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_RaisesEvent_OnlyOnce_EvenWithRepeatedCalls()
        {
            var fanService = MakeFanService(out var logging);
            int eventCount = 0;
            fanService.RpmSanityCheckWarning += (_, __) => eventCount++;

            // Start timer and backdate
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);
            var field = typeof(FanService).GetField("_zeroRpmWithDutyStartTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-40));

            // Multiple calls should still only raise the event once
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);

            eventCount.Should().Be(1, "warning should fire exactly once per zero-RPM episode");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_ClearsWarning_WhenRpmRecovers()
        {
            var fanService = MakeFanService(out var logging);
            bool eventRaised = false;
            fanService.RpmSanityCheckWarning += (_, __) => eventRaised = true;

            // Start and expire the timer
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);
            var field = typeof(FanService).GetField("_zeroRpmWithDutyStartTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-35));
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 0);
            eventRaised.Should().BeTrue();

            // Simulate RPM recovery — clear the warning flag
            fanService.DismissRpmSanityWarning();

            // Re-introduce healthy RPM: subsequent checks should stay silent
            int eventCount = 0;
            fanService.RpmSanityCheckWarning += (_, __) => eventCount++;
            fanService.CheckRpmSanity(dutyPercent: 60, rpmReading: 3200);

            eventCount.Should().Be(0, "warning should not re-fire after RPM has recovered");
            logging.Dispose();
        }

        [Fact]
        public void CheckRpmSanity_RaisesEvent_After30Seconds_Of_HighRpmWithZeroDuty()
        {
            var fanService = MakeFanService(out var logging);
            OmenCore.Services.RpmSanityCheckEventArgs? capturedArgs = null;
            fanService.RpmSanityCheckWarning += (_, args) => capturedArgs = args;

            fanService.CheckRpmSanity(dutyPercent: 0, rpmReading: 3200);

            var field = typeof(FanService).GetField("_highRpmWithZeroDutyStartTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field.Should().NotBeNull("_highRpmWithZeroDutyStartTime field must exist for time simulation");
            field!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-35));

            fanService.CheckRpmSanity(dutyPercent: 0, rpmReading: 3200);

            capturedArgs.Should().NotBeNull("warning event must fire after 30-second threshold for high RPM with 0% duty");
            capturedArgs!.DutyPercent.Should().Be(0);
            capturedArgs.RpmReading.Should().Be(3200);
            capturedArgs.Message.Should().Contain("requested duty is 0%");
            logging.Dispose();
        }
    }
}
