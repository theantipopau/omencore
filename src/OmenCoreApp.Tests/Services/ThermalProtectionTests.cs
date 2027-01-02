using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    [Collection("Config Isolation")]
    public class ThermalProtectionTests
    {
        public ThermalProtectionTests()
        {
            var tmp = Path.Combine(Path.GetTempPath(), "OmenCoreTests", Guid.NewGuid().ToString());
            Directory.CreateDirectory(tmp);
            Environment.SetEnvironmentVariable("OMENCORE_CONFIG_DIR", tmp);
        }

        private class MockThermalProvider : OmenCore.Hardware.ThermalSensorProvider
        {
            public MockThermalProvider() : base(new MockHardwareMonitorBridge())
            {
            }

            private class MockHardwareMonitorBridge : OmenCore.Hardware.IHardwareMonitorBridge
            {
                public string MonitoringSource => "Mock";
                
                public System.Threading.Tasks.Task<OmenCore.Models.MonitoringSample> ReadSampleAsync(System.Threading.CancellationToken token)
                {
                    return System.Threading.Tasks.Task.FromResult(new OmenCore.Models.MonitoringSample 
                    { 
                        CpuTemperatureC = 50, 
                        GpuTemperatureC = 50 
                    });
                }
                
                public System.Threading.Tasks.Task<bool> TryRestartAsync() => System.Threading.Tasks.Task.FromResult(false);
            }
        }

        private class TrackingFanController : OmenCore.Hardware.IFanController
        {
            public bool IsAvailable => true;
            public string Status => "Test";
            public string Backend { get; set; } = "Test";
            public bool IsHoldActive => false;
            public List<int> SetFanSpeedCalls { get; } = new();
            public List<string> ApplyMaxCoolingCalls { get; } = new();
            public List<string> RestoreAutoControlCalls { get; } = new();
            public int SetFanSpeedCallCount => SetFanSpeedCalls.Count;

            public bool ApplyPreset(FanPreset preset)
            {
                ApplyPresetCalls.Add(preset.Name);
                return ApplyPresetResult?.Invoke(preset) ?? true;
            }
            public List<string> ApplyPresetCalls { get; } = new();
            public Func<FanPreset, bool>? ApplyPresetResult { get; set; }
            public bool RejectFanSpeedWrites { get; set; }
            public bool ApplyCustomCurve(IEnumerable<FanCurvePoint> curve) => true;
            public bool SetFanSpeed(int percent)
            {
                SetFanSpeedCalls.Add(percent);
                return !RejectFanSpeedWrites;
            }
            public bool SetFanSpeeds(int cpuPercent, int gpuPercent) => true;
            public bool SetMaxFanSpeed(bool enabled) => true;
            public bool SetPerformanceMode(string modeName) => true;
            public bool RestoreAutoControl()
            {
                RestoreAutoControlCalls.Add("RestoreAutoControl");
                return true;
            }
            public IEnumerable<FanTelemetry> ReadFanSpeeds() => new[] { new FanTelemetry { Name = "CPU Fan", SpeedRpm = 1000, DutyCyclePercent = 40 } };
            public bool ApplyMaxCoolingShouldFail { get; set; }
            public bool ApplyMaxCooling() { ApplyMaxCoolingCalls.Add("ApplyMaxCooling"); return !ApplyMaxCoolingShouldFail; }
            public bool ApplyAutoMode() => true;
            public bool ApplyQuietMode() => true;
            public bool ResetEcToDefaults() => true;
            public bool ApplyThrottlingMitigation() => true;
            public void Dispose() { }
            public bool VerifyMaxApplied(out string details) { details = ""; return true; }
        }

        private static void BackdateEmergency(FanService fanService)
        {
            typeof(FanService).GetField("_thermalEmergencySince", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(fanService, DateTime.UtcNow.AddSeconds(-11));
        }

        [Fact]
        public void ThermalProtection_DisabledByDefault_DoesNotInterfere()
        {
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            // Disable thermal protection
            fanService.ThermalProtectionEnabled = false;

            // Even at emergency temp, thermal protection should not activate
            fanService.IsThermalProtectionActive.Should().BeFalse("thermal protection is disabled");
            controller.SetFanSpeedCallCount.Should().Be(0, "no fan commands should be issued when thermal protection is disabled");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_EmergencyThreshold_RaisesOnTheSecondSampleHeldTenSeconds()
        {
            // At 95°C (emergency), thermal protection activates on the second consecutive poll (5.0.1, #222/#249:
            // a single 2-3 s Tctl spike or a mis-chosen ACPI zone sample used to force 100 % on its own)
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            // Enable thermal protection (default is enabled)
            fanService.ThermalProtectionEnabled = true;

            // Simulate a monitor cycle that triggers CheckThermalProtection
            // (using reflection since it's private)
            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method.Should().NotBeNull();
            method!.Invoke(fanService, new object[] { 95.0, 50.0 });
            BackdateEmergency(fanService); // held 11 s, past the 10 s confirmation (#286)
            fanService.IsThermalProtectionActive.Should().BeFalse("one sample at 95°C is not yet an emergency");
            controller.SetFanSpeedCalls.Should().BeEmpty();

            method.Invoke(fanService, new object[] { 95.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeTrue("thermal protection should activate at 95°C on the second sample once held 10 s");
            controller.SetFanSpeedCalls.Should().Contain(100, "emergency should immediately command 100% fan speed");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_WarningThreshold_RequiresDebounce()
        {
            // At 90°C (warning), thermal protection should require 5s debounce
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // First call at 90°C - should not activate (needs 5s debounce)
            method!.Invoke(fanService, new object[] { 90.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeFalse("single call at 90°C should not activate without debounce");

            // Backdate the threshold timer to simulate 5+ seconds passing
            var field = typeof(FanService).GetField("_thermalAboveThresholdSince",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field.Should().NotBeNull();
            field!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-6));

            // Second call after simulated debounce - should activate
            method.Invoke(fanService, new object[] { 90.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeTrue("after 5s debounce at 90°C, thermal protection should activate");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_RateLimit_PreventsHammering()
        {
            // Thermal protection should rate-limit EC writes to prevent hammering
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // First two calls activate thermal protection (emergency needs two consecutive samples)
            method!.Invoke(fanService, new object[] { 95.0, 50.0 });
            BackdateEmergency(fanService); // held 11 s, past the 10 s confirmation (#286)
            method.Invoke(fanService, new object[] { 95.0, 50.0 });
            int callsAfterFirst = controller.SetFanSpeedCallCount;
            callsAfterFirst.Should().Be(1, "first emergency should command fan speed");

            // Immediate second call should be rate-limited
            method.Invoke(fanService, new object[] { 95.0, 50.0 });
            int callsAfterSecond = controller.SetFanSpeedCallCount;
            callsAfterSecond.Should().Be(1, "second call within 15s should be rate-limited");

            // Simulate time passing (15+ seconds)
            var writeTimeField = typeof(FanService).GetField("_lastThermalFanWriteTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            writeTimeField.Should().NotBeNull();
            writeTimeField!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-16));

            // Third call after rate limit window should send keepalive
            method.Invoke(fanService, new object[] { 95.0, 50.0 });
            int callsAfterThird = controller.SetFanSpeedCallCount;
            callsAfterThird.Should().Be(2, "after 15s, keepalive should re-apply fan speed");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_InvalidTemps_Ignored()
        {
            // Thermal protection should ignore obviously invalid temperature readings
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // Call with invalid CPU temp (200°C is above 150°C max sane)
            method!.Invoke(fanService, new object[] { 200.0, 50.0 });

            fanService.IsThermalProtectionActive.Should().BeFalse("invalid temps should not trigger thermal protection");
            controller.SetFanSpeedCallCount.Should().Be(0, "no fan commands should be issued for invalid temps");

            logging.Dispose();
        }

        [Fact]
        public void ApplyMaxCooling_ControllerReportsFailure_DoesNotClaimMaxModeActive()
        {
            // Regression test: ApplyMaxCooling() previously reported "Max cooling mode active"
            // and set the internal fan-mode field to "Max" unconditionally, even when the
            // underlying controller write failed (e.g. a transient WMI busy error). That left
            // callers reading a confirmed "Max" state back after a genuine write failure -
            // most importantly the thermal-critical safety-override path in MainViewModel,
            // which reads GetCurrentFanMode() right after calling this to decide whether the
            // emergency response actually took effect.
            var logging = new LoggingService();
            logging.Initialize();

            // WMI backend: FanService deliberately skips its defensive non-WMI SetFanSpeed(100)
            // re-write for WMI (relies on the controller's own keepalive), so this is the
            // specific path where a failed ApplyMaxCooling() write has no fallback recovery.
            var controller = new TrackingFanController { ApplyMaxCoolingShouldFail = true, Backend = "WMI BIOS" };
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());

            fanService.ApplyMaxCooling();

            controller.ApplyMaxCoolingCalls.Should().HaveCount(1, "the controller write should still have been attempted");
            fanService.GetCurrentFanMode().Should().NotBe("Max", "the controller reported failure, so Max mode must not be reported as active");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_DoesNotReduceFans_IfAlreadyHigher()
        {
            // Thermal protection should not reduce fan speed if already running higher
            // BUG FIX #32: Prevents Max mode from being reduced to 85% during thermal event
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            // Start in Max mode at 100%
            fanService.ApplyMaxCooling();
            controller.SetFanSpeedCalls.Clear(); // Clear the Max apply

            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // Backdate the threshold timer to simulate 5+ seconds at 92°C
            var thresholdField = typeof(FanService).GetField("_thermalAboveThresholdSince",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            thresholdField!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-6));

            // Call thermal protection at 92°C
            method!.Invoke(fanService, new object[] { 92.0, 50.0 });

            // Thermal protection should not reduce from 100% to 85%
            controller.SetFanSpeedCalls.Should().BeEmpty("thermal protection should not reduce from 100% to 85%");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_ReleasesWithHysteresis()
        {
            // Thermal protection should require 10°C hysteresis for release (90°C threshold - 10°C = 80°C)
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            var method = typeof(FanService).GetMethod("CheckThermalProtection", 
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // Activate thermal protection at 95°C (two consecutive samples)
            method!.Invoke(fanService, new object[] { 95.0, 50.0 });
            BackdateEmergency(fanService); // held 11 s, past the 10 s confirmation (#286)
            method.Invoke(fanService, new object[] { 95.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeTrue();

            // Drop to 88°C - should still be active (need 80°C for release)
            method.Invoke(fanService, new object[] { 88.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeTrue("88°C is above 80°C release threshold");

            // Drop to 78°C (below 80°C threshold) - backdate the release timer to simulate 15+ seconds at safe temp
            var releaseField = typeof(FanService).GetField("_thermalBelowReleaseSince",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            releaseField!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-16));

            // Final call at 78°C after debounce - should release
            method.Invoke(fanService, new object[] { 78.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeFalse("after 15s at 78°C (below 80°C release threshold), thermal protection should release");

            logging.Dispose();
        }

        [Fact]
        public void ThermalProtection_EmergencyActivation_RecordsBothIndividualReadings()
        {
            // GitHub Discord reports (2026-06-23): fans spike to ~5000 RPM "for no reason" at idle
            // temps on Victus 16-s0xxx and OMEN 16-xd0xxx, then drop back. The emergency tier is
            // deliberately no-debounce (safety critical — see ThermalProtection_EmergencyThreshold_
            // RaisesImmediately), so a single transient/glitchy sample can visibly spike fans. This
            // does not change that behavior; it ensures the command history captures both individual
            // readings (not just maxTemp) so a future report can show whether an activation was a
            // sustained real event or a single-sample spike.
            var logging = new LoggingService();
            logging.Initialize();

            var controller = new TrackingFanController();
            var thermalProvider = new MockThermalProvider();
            var notificationService = new NotificationService(logging);

            var fanService = new FanService(controller, thermalProvider, logging, notificationService, 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;

            var method = typeof(FanService).GetMethod("CheckThermalProtection",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method!.Invoke(fanService, new object[] { 96.0, 42.0 });
            BackdateEmergency(fanService); // held 11 s, past the 10 s confirmation (#286)
            method.Invoke(fanService, new object[] { 96.0, 42.0 });

            var entry = fanService.GetCommandHistorySnapshot()
                .FirstOrDefault(e => e.Command == "ThermalProtection.Emergency");
            entry.Should().NotBeNull("emergency activation should be queryable in diagnostics, not just the app log");
            entry!.Details.Should().Contain("cpu=96").And.Contain("gpu=42",
                "both individual readings must be recorded, not just the combined maxTemp");
        }

        // ───────────────── what the thermal release restores ─────────────────

        private static (FanService fanService, TrackingFanController controller, MethodInfo check) CreateReleaseHarness(
            TrackingFanController? controllerOverride = null)
        {
            var logging = new LoggingService();
            logging.Initialize();
            var controller = controllerOverride ?? new TrackingFanController();
            var fanService = new FanService(controller, new MockThermalProvider(), logging, new NotificationService(logging), 1000, new ResumeRecoveryDiagnosticsService());
            fanService.ThermalProtectionEnabled = true;
            var check = typeof(FanService).GetMethod("CheckThermalProtection",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            return (fanService, controller, check);
        }

        /// <summary>Simulates that a debounce/floor timer started the given number of seconds ago.</summary>
        private static void Backdate(FanService fanService, string field, double seconds)
        {
            var member = typeof(FanService).GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            member.Should().NotBeNull($"{field} is the timer this test moves");
            member!.SetValue(fanService, DateTime.UtcNow.AddSeconds(-seconds));
        }

        private static void Emergency(FanService fanService, MethodInfo check)
        {
            check.Invoke(fanService, new object[] { 95.0, 50.0 });
            BackdateEmergency(fanService); // held 11 s, past the 10 s confirmation (#286)
            check.Invoke(fanService, new object[] { 95.0, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeTrue("two consecutive samples at 95 °C held 10 s are an emergency");
        }

        private static void ReleaseAt(FanService fanService, MethodInfo check, double maxTemp)
        {
            Backdate(fanService, "_thermalBelowReleaseSince", 16);
            check.Invoke(fanService, new object[] { maxTemp, 50.0 });
            fanService.IsThermalProtectionActive.Should().BeFalse("16 s below the release threshold ends the event");
        }

        [Fact]
        public void ThermalRelease_WithAutoSelectedDuringTheEvent_ReturnsToAuto_AndDoesNotBringMaxBack()
        {
            // The release used to restore a snapshot of the selection taken when the event began.
            // With Max selected before and Auto selected during the event that forced the fans
            // back to maximum - with no notification, so the mode shown stayed Auto.
            var (fanService, controller, check) = CreateReleaseHarness();
            fanService.ApplyMaxCooling();
            fanService.GetCurrentFanMode().Should().Be("Max");
            controller.ApplyMaxCoolingCalls.Clear();
            controller.SetFanSpeedCalls.Clear();
            controller.RestoreAutoControlCalls.Clear();

            Emergency(fanService, check);

            // The user switches to Auto while the event is still on.
            fanService.ApplyAutoMode().Should().BeTrue();
            controller.RestoreAutoControlCalls.Clear();
            controller.SetFanSpeedCalls.Clear();
            controller.ApplyMaxCoolingCalls.Clear();
            controller.ApplyPresetCalls.Clear();

            ReleaseAt(fanService, check, 60.0);

            controller.ApplyMaxCoolingCalls.Should().BeEmpty("Max was left during the event; the release must not bring it back");
            controller.SetFanSpeedCalls.Should().BeEmpty("60 °C is below the release-floor temperature, so no floor is written");
            controller.ApplyPresetCalls.Should().Equal(new[] { "Auto" }, "Auto is what is selected now: its preset is re-applied, which hands the fans to the BIOS");
            controller.RestoreAutoControlCalls.Should().BeEmpty("one hand-off per release: a second one would only repeat the firmware writes");
            fanService.GetCurrentFanMode().Should().Be("Auto");
        }

        [Fact]
        public void ThermalRelease_WhenTheAutoPresetIsRefused_HandsTheFansToTheBiosDirectly()
        {
            var (fanService, controller, check) = CreateReleaseHarness(new TrackingFanController { ApplyPresetResult = _ => false });
            fanService.ApplyAutoMode().Should().BeTrue();

            Emergency(fanService, check);
            controller.RestoreAutoControlCalls.Clear();
            controller.ApplyPresetCalls.Clear();

            ReleaseAt(fanService, check, 60.0);

            controller.ApplyPresetCalls.Should().Equal(new[] { "Auto" }, "the Auto preset is tried first");
            controller.RestoreAutoControlCalls.Should().ContainSingle("a refused preset must not leave the thermal level in place unowned");
        }

        [Fact]
        public void ThermalRelease_WithTheAutoPresetSelected_AndStillWarm_WritesTheFloorAfterTheHandOff()
        {
            // v2.3.1 is kept as it was: the Auto preset is re-applied, then the manual floor.
            var (fanService, controller, check) = CreateReleaseHarness();
            fanService.ApplyAutoMode().Should().BeTrue();

            Emergency(fanService, check);
            controller.SetFanSpeedCalls.Clear();
            controller.RestoreAutoControlCalls.Clear();
            controller.ApplyPresetCalls.Clear();

            ReleaseAt(fanService, check, 78.0);

            controller.ApplyPresetCalls.Should().Equal(new[] { "Auto" });
            controller.RestoreAutoControlCalls.Should().BeEmpty();
            controller.SetFanSpeedCalls.Should().Equal(new[] { 40 }, "78 °C is warm: the 40 % floor goes on top of the hand-off");
        }

        [Fact]
        public void ThermalRelease_MaxStillSelected_ReappliesMax()
        {
            // The protection itself is untouched: Max selected before and after the event comes back.
            var (fanService, controller, check) = CreateReleaseHarness();
            fanService.ApplyMaxCooling();
            controller.ApplyMaxCoolingCalls.Clear();
            controller.SetFanSpeedCalls.Clear();

            Emergency(fanService, check);
            controller.SetFanSpeedCalls.Clear();
            controller.ApplyMaxCoolingCalls.Clear();

            ReleaseAt(fanService, check, 60.0);

            controller.ApplyMaxCoolingCalls.Should().ContainSingle("Max is still what is selected");
            controller.SetFanSpeedCalls.Should().ContainSingle().Which.Should().Be(100);
            fanService.GetCurrentFanMode().Should().Be("Max");
        }

        [Fact]
        public void ThermalRelease_AfterAnEarlierReleaseFloor_DoesNotRestoreThatFloorByHand()
        {
            // 8F1C field log 2026-11-27: a 40 % release floor was handed back to the BIOS at
            // 20:55:09. The next emergency began at 20:56:19 and its release, sixteen seconds
            // later, logged "Restoring fan speed 40% after thermal protection" - a level written
            // by hand and then rewritten by the keepalive every 20 s, with the mode reading Auto.
            var (fanService, controller, check) = CreateReleaseHarness();

            // First event, released while warm: the floor.
            Emergency(fanService, check);
            ReleaseAt(fanService, check, 78.0);
            controller.SetFanSpeedCalls.Should().Contain(40, "78 °C is warm: the fans get the 40 % floor first");

            // The floor runs out: the BIOS gets the fans back.
            controller.RestoreAutoControlCalls.Clear();
            Backdate(fanService, "_thermalReleaseFloorSince", 61);
            check.Invoke(fanService, new object[] { 70.0, 50.0 });
            controller.RestoreAutoControlCalls.Should().ContainSingle("an expired floor is handed back to the BIOS");

            // Second event, released cool, still in Auto with no preset.
            Emergency(fanService, check);
            controller.SetFanSpeedCalls.Clear();
            controller.RestoreAutoControlCalls.Clear();
            ReleaseAt(fanService, check, 60.0);

            controller.SetFanSpeedCalls.Should().BeEmpty("the 40 % of the earlier floor is not a state to restore; nothing manual is applied in Auto");
            controller.RestoreAutoControlCalls.Should().ContainSingle("the BIOS gets the fans back");
            fanService.GetCurrentFanMode().Should().Be("Auto");
        }

        [Fact]
        public void ThermalRelease_FloorWriteRefused_KeepsTheThermalLevel_AndDoesNotHandWarmFansToTheBios()
        {
            // The floor exists because BIOS auto drops to 0 RPM on some models in the warm
            // band. When the floor write is refused the fans keep the thermal level instead:
            // handing them to the BIOS while still warm is the one thing not to do.
            var (fanService, controller, check) = CreateReleaseHarness(new TrackingFanController { RejectFanSpeedWrites = true });

            Emergency(fanService, check);
            ReleaseAt(fanService, check, 78.0);

            controller.SetFanSpeedCalls.Last().Should().Be(40, "the floor is tried once");
            controller.RestoreAutoControlCalls.Should().BeEmpty("a warm machine is not handed to the BIOS when the floor was refused");
        }

        [Fact]
        public void ThermalRelease_WithACurveRunning_RestoresTheCurveLevel_NotTheBIOS()
        {
            var (fanService, controller, check) = CreateReleaseHarness();
            var curve = new List<FanCurvePoint>
            {
                new() { TemperatureC = 40, FanPercent = 30 },
                new() { TemperatureC = 80, FanPercent = 55 }
            };
            var curveLock = typeof(FanService).GetField("_curveLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var enableCurve = typeof(FanService).GetMethod("EnableCurve", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var lastApplied = typeof(FanService).GetField("_lastAppliedFanPercent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            lock (curveLock.GetValue(fanService)!)
            {
                enableCurve.Invoke(fanService, new object?[] { curve, null });
                lastApplied.SetValue(fanService, 55);   // what the curve engine wrote before the event
            }
            fanService.IsCurveActive.Should().BeTrue();

            Emergency(fanService, check);
            controller.SetFanSpeedCalls.Clear();
            ReleaseAt(fanService, check, 60.0);

            controller.SetFanSpeedCalls.Should().ContainSingle().Which.Should().Be(55,
                "the curve's own last level goes back until its next tick; 60 °C needs no floor");
            controller.RestoreAutoControlCalls.Should().BeEmpty("a curve, not the BIOS, owns the level");
        }

        [Fact]
        public async Task HandOffWatch_FansStillAtMaximumOnACoolMachine_ReachesTheService()
        {
            // The controller's post-hand-off watch (8F1C) reports through the wrapper; the
            // service records it and raises it for the UI.
            var logging = new LoggingService();
            logging.Initialize();
            var firmware = new OmenCoreApp.Tests.Hardware.SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            using var controller = new OmenCore.Hardware.WmiFanController(
                null, null, injectedWmiBios: firmware, strictFanModeReadback: false,
                allowV1AutoModeFloorClear: false, confirmHandoffByLevel: true);
            controller.HandoffWatchSuspended = () => false;   // other test classes hold fan write leases
            var delay = new OmenCoreApp.Tests.Hardware.HandoffWatchStepper(firmware);
            controller.HandoffConfirmationDelay = delay.Delay;
            var wrapper = new OmenCore.Hardware.WmiFanControllerWrapper(controller, logging);
            var fanService = new FanService(wrapper, new MockThermalProvider(), logging, new NotificationService(logging), 1000, new ResumeRecoveryDiagnosticsService());
            var reported = new List<string>();
            fanService.FanHandoffUnconfirmed += (_, mode) => reported.Add(mode);
            // The monitor loop is not running here; say what it would have polled (55 °C: cool).
            typeof(FanService).GetField("_latestMaxTempC", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(fanService, 55.0);

            fanService.ApplyPreset(new FanPreset { Name = "Max" }).Should().BeTrue();
            firmware.Advance(20);
            fanService.ApplyAutoMode().Should().BeTrue();

            await delay.StepAsync(controller, OmenCore.Hardware.WmiFanController.HandoffConfirmSamples * 2);
            var finished = await Task.WhenAny(controller.PendingHandoffConfirmation!, Task.Delay(TimeSpan.FromSeconds(10)));
            finished.Should().Be(controller.PendingHandoffConfirmation);

            reported.Should().ContainSingle("the switch to Auto was accepted and the fans stayed at maximum on a cool machine")
                .Which.Should().Be("Auto", "the report names the canonical mode that was requested");
            var entry = fanService.GetCommandHistorySnapshot().FirstOrDefault(e => e.Command == "HandoffUnconfirmed");
            entry.Should().NotBeNull("the report belongs in the fan command history, not only in the log");
            entry!.Success.Should().BeFalse();

            fanService.Dispose();
            logging.Dispose();
        }
    }
}
