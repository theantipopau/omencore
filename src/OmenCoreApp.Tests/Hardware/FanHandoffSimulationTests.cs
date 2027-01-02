using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Models;
using Xunit;

namespace OmenCoreApp.Tests.Hardware
{
    /// <summary>
    /// Drives the real <see cref="WmiFanController"/> against a model of the 8F1C firmware
    /// (OMEN 16-am2xxx, BIOS F.06), the board whose owner reported the fans staying at maximum
    /// after Max → Auto/Quiet.
    ///
    /// The model was rebuilt from the field logs after a first version turned out wrong: it had
    /// a sticky Max flag and "SetFanMax(true) accepted but the fans do not move", neither of
    /// which any log shows. Every rule of the model cites the line it comes from; the fault
    /// knobs are hypotheses and their tests only say what the controller would do.
    /// </summary>
    public class FanHandoffSimulationTests
    {
        /// <summary>
        /// The controller as FanControllerFactory builds it for 8F1C: conservative profile
        /// (no V1 floor clear - "skipped SetFanLevel(0, 0) ... conservative WMI profile" in every
        /// field log), hand-offs watched by level readback.
        /// </summary>
        private static WmiFanController CreateController(
            SimulatedOmen16Am2 firmware,
            bool confirmHandoffByLevel = true,
            bool allowV1AutoModeFloorClear = false)
        {
            var controller = new WmiFanController(
                null,
                null,
                injectedWmiBios: firmware,
                strictFanModeReadback: false,
                allowV1AutoModeFloorClear: allowV1AutoModeFloorClear,
                confirmHandoffByLevel: confirmHandoffByLevel);

            // The watch stands down while any fan write lease is held anywhere in this process,
            // and other test classes hold one while these run. These tests never do.
            controller.HandoffWatchSuspended = () => false;
            return controller;
        }

        private static readonly FanPreset MaxPreset = new() { Name = "Max" };
        private static readonly FanPreset AutoPreset = new() { Name = "Auto", Mode = FanMode.Auto };
        private static readonly FanPreset QuietPreset = new() { Name = "Quiet", Mode = FanMode.Quiet };
        private const int Ceiling = SimulatedOmen16Am2.CeilingLevel;

        // ───────────────────────── what the field logs show ─────────────────────────

        [Fact]
        public void Max_IsVerifiedWhileTheLevelRamps_AndNoCeilingLevelIsStackedOnTop()
        {
            // 2026-12-04 04:45:42-48: the level was still climbing (below 40 for the whole
            // 5 s window), so "Failed after 5 attempts" fired and SetFanLevel(100, 100) was sent
            // on a Max that was already engaging.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);

            controller.ApplyPreset(MaxPreset).Should().BeTrue();

            firmware.LevelCallsSnapshot.Should().NotContain(((byte)100, (byte)100),
                "a level that climbs steadily across the window is Max working on a slew-limited board, not a failed command");
            firmware.MaxEnableCalls.Should().Be(1, "exactly one Max command is needed");
            controller.IsManualControlActive.Should().BeTrue();
        }

        [Fact]
        public void Model_RampUnderMax_MatchesTheFieldLog()
        {
            // 2026-11-27 18:41:31 SetFanMax(true): level 37 at +7 s, 47 at +11 s, 50 at +15 s.
            // The ramp is a property of the firmware model itself, timed from the Max command;
            // the controller's verified Max now takes a few seconds before it returns, so drive
            // the model directly here.
            var firmware = new SimulatedOmen16Am2();
            firmware.SetFanMax(true).Should().BeTrue();
            firmware.RestartClock();

            firmware.Advance(7);
            firmware.Level.Should().BeInRange(34, 41, "field log: 37 at +7 s");
            firmware.Advance(4);
            firmware.Level.Should().BeInRange(43, 50, "field log: 47 at +11 s");
            firmware.Advance(4);
            firmware.Level.Should().BeInRange(47, 50, "field log: 50 at +15 s");
            firmware.Advance(15);
            firmware.Level.Should().Be(Ceiling, "the level stays at the board's ceiling under Max");
        }

        [Fact]
        public void AutoAfterMax_IsAccepted_AndTheLevelLeavesTheMaximumLikeInTheFieldLog()
        {
            // 2026-12-04 04:46:21.98-04:46:26.41: SetFanMax(false), Default and the level hint
            // were all accepted in 0.4 s, and the level still read 43 after 4.4 s.
            // 04:45:51.04-04:46:08: after another accepted hand-off it was below 40 by 17 s.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(AutoPreset).Should().BeTrue();

            firmware.GetFanMax().Should().BeFalse("every clear in the field log was accepted and the flag reads clear in auto");
            firmware.ModeCallsSnapshot.Last().Should().Be(HpWmiBios.FanMode.Default);
            controller.IsManualControlActive.Should().BeFalse();

            firmware.Advance(Math.Max(0, 4.4 - firmware.SecondsSinceLastMaxRelease));
            firmware.Level.Should().BeInRange(38, 47,
                "the level is still near the maximum four seconds after an accepted hand-off (field log: 43)");
            firmware.Advance(17 - 4.4);
            firmware.Level.Should().BeLessThan(40,
                "and out of the maximum band by seventeen seconds (field log: below 40)");
        }

        [Fact]
        public void QuietAfterMax_ClearsTheLatchAndWritesTheCoolPolicy()
        {
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.ApplyPreset(MaxPreset).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(QuietPreset).Should().BeTrue();

            firmware.GetFanMax().Should().BeFalse();
            firmware.ModeCallsSnapshot.Last().Should().Be(HpWmiBios.FanMode.Cool);
        }

        [Fact]
        public void TrayQuietPath_SetPerformanceModeFromMax_ReleasesTheLatchWithOneClear()
        {
            // FanService.ApplyQuietMode -> wrapper -> controller.SetPerformanceMode("Cool")
            // (2026-12-04 04:46:23.89 "Performance mode set: Cool → Cool").
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.SetPerformanceMode("Cool").Should().BeTrue();

            firmware.SetFanMaxCallsSnapshot.Should().Equal(new[] { true, false },
                "the flag reads set before and clear after one documented clear; nothing else is needed");
            firmware.ModeCallsSnapshot.Last().Should().Be(HpWmiBios.FanMode.Cool);
        }

        [Fact]
        public void AutoQuickMode_FromMax_ReleasesTheLatch()
        {
            // FanService.ApplyAutoMode -> wrapper -> controller.RestoreAutoControl()
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.RestoreAutoControl().Should().BeTrue();

            firmware.GetFanMax().Should().BeFalse();
            firmware.ModeCallsSnapshot.Last().Should().Be(HpWmiBios.FanMode.Default);
            controller.IsManualControlActive.Should().BeFalse();
        }

        [Fact]
        public void RapidSwitching_EndsOnTheLastSelection()
        {
            // 2026-12-04 04:46:07-04:46:29: Max, Auto, Quiet, Auto, Max, Auto.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);

            controller.ApplyPreset(MaxPreset).Should().BeTrue();
            controller.ApplyPreset(AutoPreset).Should().BeTrue();
            controller.ApplyPreset(QuietPreset).Should().BeTrue();
            controller.ApplyPreset(AutoPreset).Should().BeTrue();
            controller.ApplyPreset(MaxPreset).Should().BeTrue();

            controller.ApplyPreset(AutoPreset).Should().BeTrue();

            firmware.GetFanMax().Should().BeFalse();
            firmware.ModeCallsSnapshot.Last().Should().Be(HpWmiBios.FanMode.Default);
            firmware.IsFansForced.Should().BeFalse("the last selection was Auto, so nothing may keep forcing the fans");
        }

        // ───────────────────── boards other than 8F1C keep the fallback ─────────────────────

        [Fact]
        public void FlatReadbackUnderMax_StillTakesTheCeilingFallback_AndRollsBackWhenItDoesNothing()
        {
            // A board where Max and level writes are accepted and change nothing: the climb
            // rule does not apply, so the pre-existing fallback and its rollback stay as they were.
            var firmware = new SimulatedOmen16Am2 { MaxAcceptedWithoutEffect = true, LevelWritesIgnored = true };
            using var controller = CreateController(firmware);

            controller.ApplyPreset(MaxPreset).Should().BeFalse("neither Max nor the ceiling level moved the fans");

            firmware.LevelCallsSnapshot.Should().Contain(((byte)100, (byte)100), "the ceiling fallback is still tried");
            firmware.GetFanMax().Should().BeFalse("the rollback must not leave the firmware latched in Max");
            controller.IsManualControlActive.Should().BeFalse();
        }

        [Fact]
        public void SetMaxFanSpeed_WhenTheReadbackDoesNotRespond_RollsBackInsteadOfReportingMax()
        {
            // Max and level writes accepted and nothing moves: the command used to be reported
            // as applied on acceptance alone while the tray and the hotkeys announced Max.
            var firmware = new SimulatedOmen16Am2 { MaxAcceptedWithoutEffect = true, LevelWritesIgnored = true };
            using var controller = CreateController(firmware);

            controller.SetMaxFanSpeed(true).Should().BeFalse("the fan readback never showed maximum");
            firmware.LevelCallsSnapshot.Should().Contain(((byte)100, (byte)100), "the same ceiling fallback the Max preset takes");
            firmware.GetFanMax().Should().BeFalse("the rollback must not leave the firmware latched in Max");
            controller.IsManualControlActive.Should().BeFalse();
        }

        [Fact]
        public void SetMaxFanSpeed_WhenTheBoardAnswersNoReadback_KeepsTheAcceptedCommand()
        {
            // A board that answers neither GetFanRpmDirect nor GetFanLevel has nothing to verify
            // against: as before, the accepted command is the result, and no fallback is sent.
            var firmware = new SimulatedOmen16Am2 { LevelReadbackAvailable = false };
            using var controller = CreateController(firmware);

            controller.SetMaxFanSpeed(true).Should().BeTrue();
            controller.IsManualControlActive.Should().BeTrue();
            firmware.LevelCallsSnapshot.Should().NotContain(((byte)100, (byte)100), "no fallback without a readback to judge by");
            firmware.CallNamesSnapshot.Count(c => c == "GetFanLevel").Should().Be(2,
                "the verify stops after two consecutive unanswered reads");
        }

        [Fact]
        public void SetMaxFanSpeed_MissingReadbackAtTheWindowEnd_TakesTheFallbackAndConfirms()
        {
            // The board answers twice (20 -> ~23, too short a trail to call a climb) and then
            // stops answering: the window ends without a verdict although readback existed, so
            // the same ceiling fallback the Max preset takes runs and is verified once the
            // level climbs under it.
            var firmware = new SimulatedOmen16Am2 { LevelReadbackNullOnCallNumbers = new[] { 4, 5 } };
            using var controller = CreateController(firmware);

            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.LevelCallsSnapshot.Should().Contain(((byte)100, (byte)100),
                "the window ended without confirmation although the board had answered before it went quiet");
        }

        [Fact]
        public void SetMaxFanSpeed_RetriesASingleMissingReadback()
        {
            // One unanswered read is not "no readback on this board": the verify asks again (the
            // same one-second spacing as its normal attempts) and then confirms Max from the
            // climb, instead of skipping verification on a transient failure.
            var firmware = new SimulatedOmen16Am2 { LevelReadbackNullsToAnswer = 1 };
            using var controller = CreateController(firmware);

            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.LevelReadCalls.Should().BeGreaterThanOrEqualTo(4,
                "after the missing reading the climb was tracked over further probes and verified");
        }

        [Fact]
        public void CustomCurveFromMax_ReleasesTheLatchFirst()
        {
            // A linked performance curve arrives through ApplyCustomCurve; it used to write the
            // level under a set Max latch.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            firmware.ClearCallLog();

            var applied = controller.ApplyCustomCurve(new[]
            {
                new FanCurvePoint { TemperatureC = 40, FanPercent = 50 },
                new FanCurvePoint { TemperatureC = 80, FanPercent = 100 }
            });

            applied.Should().BeTrue();
            var calls = firmware.CallNamesSnapshot;
            var levelIndex = calls.FindIndex(c => c.StartsWith("SetFanLevel(", StringComparison.Ordinal));
            levelIndex.Should().BeGreaterThanOrEqualTo(0, "a manual level is written for the curve point");
            var releaseIndex = calls.IndexOf("SetFanMax(false)");
            releaseIndex.Should().BeGreaterThanOrEqualTo(0, "the Max latch is released first");
            releaseIndex.Should().BeLessThan(levelIndex, "a level written under a set latch would be overridden");
            firmware.GetFanMax().Should().BeFalse();
            var maxModeField = typeof(WmiFanController).GetField("_isMaxModeActive", BindingFlags.NonPublic | BindingFlags.Instance);
            maxModeField.Should().NotBeNull();
            maxModeField!.GetValue(controller).Should().Be(false,
                "the curve owns the level now; a Max hold left in this state would make the keepalive re-assert SetFanMax(true) over it");
        }

        [Fact]
        public void SetMaxFanSpeed_RetriesAMissingReadbackAfterAnAnsweredOne()
        {
            // First read answers, second read is a transient null: that is not "two in a row
            // with no readback". The verify must continue from the trail it already has instead
            // of ending at the gap and taking the level-ceiling fallback on a Max that is ramping.
            var firmware = new SimulatedOmen16Am2 { LevelReadbackNullOnCallNumbers = new[] { 2 } };
            using var controller = CreateController(firmware);

            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.LevelCallsSnapshot.Should().NotContain(((byte)100, (byte)100),
                "a single gap in the readback is not a failed verification");
            firmware.CallNamesSnapshot.Count(c => c == "GetFanLevel").Should().BeGreaterThanOrEqualTo(5,
                "the verify kept asking after the gap");
        }

        [Fact]
        public void ResetEcToDefaults_ReportsASurvivingLatch_InsteadOfSuccess()
        {
            var healthy = new SimulatedOmen16Am2();
            using (var healthyController = CreateController(healthy))
            {
                healthyController.ResetEcToDefaults().Should().BeTrue();
            }

            var firmware = new SimulatedOmen16Am2 { LatchSurvivesClear = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();

            controller.ResetEcToDefaults().Should().BeFalse("a latch that stays set overrides the whole reset");
        }

        [Fact]
        public void SetMaxFanSpeed_FailedReapplyAfterMax_DoesNotLeaveTheControllerClaimingMax()
        {
            // Controller ApplyPreset(Max) succeeded, then the service applies Max once more and
            // the fans no longer follow it. The rollback clears the firmware latch: the
            // controller must not be left Max-active (the keepalive would re-assert SetFanMax(true)
            // over the cleared latch), and no keepalive tick may bring Max back.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.ApplyPreset(MaxPreset).Should().BeTrue();
            firmware.Advance(20);
            controller.StopCountdownExtension();   // drive the callback directly

            firmware.ForcedLevelReadback = 10;
            controller.SetMaxFanSpeed(true).Should().BeFalse("the readback no longer shows Max");

            firmware.GetFanMax().Should().BeFalse("the rollback cleared the latch");
            var maxModeField = typeof(WmiFanController).GetField("_isMaxModeActive", BindingFlags.NonPublic | BindingFlags.Instance)!;
            maxModeField.GetValue(controller).Should().Be(false,
                "a cleared latch cannot sit behind a Max-active state");
            controller.IsManualControlActive.Should().Be(false);

            var maxCallsBefore = firmware.SetFanMaxCallsSnapshot.Count;
            var callback = typeof(WmiFanController).GetMethod("CountdownExtensionCallback", BindingFlags.NonPublic | BindingFlags.Instance)!;
            for (var i = 0; i < 3; i++)
            {
                callback.Invoke(controller, new object?[] { null });
            }
            firmware.SetFanMaxCallsSnapshot.Count.Should().Be(maxCallsBefore, "no keepalive tick may re-assert Max after the rollback");
        }

        [Fact]
        public void UnreadableMaxFlag_GetsTheDocumentedClearOnce_NoLadder()
        {
            // Other V1 boards do not answer 0x26: there is nothing to confirm, so no extra
            // policy writes are sent on their account.
            var firmware = new SimulatedOmen16Am2 { FlagReadable = false };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.SetPerformanceMode("Balanced").Should().BeTrue();

            firmware.SetFanMaxCallsSnapshot.Should().Equal(new[] { true, false });
        }

        // ───────────────────────── hypotheses: what if it ever happens ─────────────────────────

        [Fact]
        public void LatchThatSurvivesItsClear_IsReported_NotClaimedAsAuto()
        {
            var firmware = new SimulatedOmen16Am2 { LatchSurvivesClear = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(AutoPreset).Should().BeFalse("with the latch still set the preset would be a label change only");

            firmware.GetFanMax().Should().BeTrue();
            firmware.MaxDisableCalls.Should().BeGreaterThanOrEqualTo(4, "the reset's own clear plus the three-step ladder");
        }

        [Fact]
        public void RejectedFloorClearWrite_RefusesTheAutoHandOff_WhereTheFloorClearIsEnabled()
        {
            // 8E41 and the other V1 boards that send SetFanLevel(0, 0) on the hand-off; 8F1C
            // does not (conservative profile), and its hint write being refused is logged only.
            var firmware = new SimulatedOmen16Am2 { RejectLevelWrites = true };
            using var controller = CreateController(firmware, allowV1AutoModeFloorClear: true);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(AutoPreset).Should().BeFalse("the level write was refused; Auto must not be reported");
        }

        [Fact]
        public void RejectedHintWrite_IsLoggedOnly_OnABoardWithoutTheFloorClear()
        {
            // The 8F1C configuration: the hint is not the hand-off itself, so BIOS auto is reported.
            var firmware = new SimulatedOmen16Am2 { RejectLevelWrites = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(AutoPreset).Should().BeTrue();
            firmware.GetFanMax().Should().BeFalse();
        }

        [Fact]
        public void ManualLevelFromMax_ReleasesTheLatchBeforeWritingTheLevel()
        {
            // The thermal-protection floor ("Fan speed set to 40% (Level: 22)") and curve ticks.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            firmware.ClearCallLog();

            controller.SetFanSpeed(40).Should().BeTrue();

            var calls = firmware.CallNamesSnapshot;
            calls.Should().Contain("SetFanMax(false)", "Max has to be released first");
            calls.IndexOf("SetFanMax(false)").Should().BeLessThan(calls.IndexOf("SetFanLevel(22,22)"),
                "a level written under a set latch would be overridden");
            firmware.GetFanMax().Should().BeFalse();
        }

        [Fact]
        public void PerFanLevelsFromMax_ReleaseTheLatchFirst()
        {
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            firmware.ClearCallLog();

            controller.SetFanSpeeds(40, 40).Should().BeTrue();

            var calls = firmware.CallNamesSnapshot;
            calls.Should().Contain("SetFanMax(false)", "Max has to be released first");
            var firstManualLevel = calls.FindIndex(c => c.StartsWith("SetFanLevel(", StringComparison.Ordinal) && !c.Contains("(0,0)", StringComparison.Ordinal));
            firstManualLevel.Should().BeGreaterThanOrEqualTo(0, "a manual level is written for a 40% request");
            calls.IndexOf("SetFanMax(false)").Should().BeLessThan(firstManualLevel,
                "the latch is released before any manual level is written");
            firmware.GetFanMax().Should().BeFalse();
        }

        [Fact]
        public void SetMaxFanSpeedFalse_ConfirmsTheReleaseByReadback()
        {
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.SetMaxFanSpeed(false).Should().BeTrue();
            firmware.GetFanMax().Should().BeFalse();

            var stuck = new SimulatedOmen16Am2 { LatchSurvivesClear = true };
            using var stuckController = CreateController(stuck);
            stuckController.SetMaxFanSpeed(true).Should().BeTrue();
            stuckController.SetMaxFanSpeed(false).Should().BeFalse("a latch that still reads set is not reported as released");
        }

        [Fact]
        public void ManualLevel_WhileNotInMax_SendsNoMaxWrite()
        {
            // A steady curve tick must not turn into a Max write on every tick.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);

            controller.SetFanSpeed(40).Should().BeTrue();

            firmware.SetFanMaxCallsSnapshot.Should().BeEmpty("the flag reads clear and this controller holds no Max");
        }

        [Fact]
        public void QuietPolicyFromMax_WhenTheLatchSurvives_FailsBeforeAnyPolicyWrite()
        {
            var firmware = new SimulatedOmen16Am2 { LatchSurvivesClear = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.SetPerformanceMode("Quiet").Should().BeFalse();

            firmware.ModeCallsSnapshot.Should().NotContain(HpWmiBios.FanMode.Cool,
                "a Cool policy written under a set latch would be overridden; the previous mode is kept instead");
        }

        [Fact]
        public void QuietPolicyFromMax_ReportsAFloorReleaseTheFirmwareRejects()
        {
            // SetPerformanceMode used to discard the result of this write (boards that send it).
            var firmware = new SimulatedOmen16Am2 { RejectLevelWrites = true };
            using var controller = CreateController(firmware, allowV1AutoModeFloorClear: true);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.SetPerformanceMode("Quiet").Should().BeFalse("the manual floor could not be released under the new policy");
        }

        [Fact]
        public void QuietPolicyFromMax_ALatchThatReadsSetAgainAfterThePolicyWrite_GetsOneClearAndNoRoundTrip()
        {
            // The readback ladder ends on the Default policy, so it must not run once the
            // target policy is written: the Cool policy would be undone while Quiet was reported.
            var firmware = new SimulatedOmen16Am2 { LatchReturnsOnPolicyWrite = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            var modeCallsBefore = firmware.ModeCallsSnapshot.Count;

            controller.SetPerformanceMode("Quiet").Should().BeTrue();

            firmware.ModeCallsSnapshot.Skip(modeCallsBefore).Should().Equal(new[] { HpWmiBios.FanMode.Cool },
                "the policy is written once and nothing replaces it");
            firmware.GetFanMax().Should().BeFalse("the latch that came back was cleared once more");
        }

        [Fact]
        public void QuietPolicyFromMax_ALatchThatStaysSetAfterThePolicyWrite_IsReported()
        {
            var firmware = new SimulatedOmen16Am2 { LatchSticksAfterPolicyWrite = true };
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            var modeCallsBefore = firmware.ModeCallsSnapshot.Count;

            controller.SetPerformanceMode("Quiet").Should().BeFalse("a set latch overrides the policy just written; the previous mode is kept");

            firmware.ModeCallsSnapshot.Skip(modeCallsBefore).Should().Equal(new[] { HpWmiBios.FanMode.Cool },
                "one plain clear after the policy write, and no ladder round trip");
            firmware.GetFanMax().Should().BeTrue();
        }

        // ───────────────────────── keepalive against user transitions ─────────────────────────

        [Fact]
        public void KeepaliveTick_WhileAWriteSequenceOwnsTheFirmware_SkipsInsteadOfWriting()
        {
            // 2026-12-04 04:45:45.61: "[FanKeepalive] ... Performance (write #1)" landed inside
            // the Max verification, 3 s after the countdown extension started.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            controller.StopCountdownExtension();   // the timer must not tick on its own during the assertions

            var gate = typeof(WmiFanController).GetField("_firmwareWriteLock", BindingFlags.NonPublic | BindingFlags.Instance);
            gate.Should().NotBeNull();
            var writeLock = gate!.GetValue(controller)!;
            var callback = typeof(WmiFanController).GetMethod("CountdownExtensionCallback", BindingFlags.NonPublic | BindingFlags.Instance);
            callback.Should().NotBeNull();

            var callsBefore = firmware.CallCount;

            void RunTickOnAnotherThread()
            {
                Exception? error = null;
                var tick = new Thread(() =>
                {
                    try
                    {
                        callback!.Invoke(controller, new object?[] { null });
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }
                });
                // The lock is re-entrant for the thread that holds it, so the tick has to run
                // where the real timer callback would: on another thread.
                tick.Start();
                tick.Join(TimeSpan.FromSeconds(5)).Should().BeTrue("the tick returns at once");
                error!.Should().BeNull("the tick itself must not fail");
            }

            lock (writeLock)
            {
                RunTickOnAnotherThread();

                firmware.CallCount.Should().Be(callsBefore, "a tick that finds a transition in progress must not touch the firmware");
            }

            RunTickOnAnotherThread();

            // Any firmware call counts: with a diagnostic run owning the fans somewhere else in
            // this process (a static flag other test classes set), the tick extends the countdown
            // instead of reading the level.
            firmware.CallCount.Should().BeGreaterThan(callsBefore, "with the firmware free again the same tick runs normally");
        }

        // ───────────────────────── level climb rule ─────────────────────────

        [Theory]
        [InlineData(new[] { 20, 23, 25, 28, 31 }, true)]   // a steady climb that stays below the verified level
        [InlineData(new[] { 37, 40, 44, 48 }, true)]       // the 2026-11-27 18:41:31 ramp, sampled every second
        [InlineData(new[] { 20, 20, 20, 20, 20 }, false)]  // Max accepted, nothing moves
        [InlineData(new[] { 38, 39, 40 }, false)]          // too short to call a climb
        [InlineData(new[] { 30, 28, 31, 33 }, false)]      // too little rise
        [InlineData(new[] { 20, 24, 23, 26, 25 }, false)]  // up and down: noise, not a ramp
        public void IsRampingTowardMax_RequiresASteadyClimb(int[] trail, bool expected)
        {
            WmiFanController.IsRampingTowardMax(trail).Should().Be(expected);
        }

        // ───────────────────────── post-hand-off watch ─────────────────────────

        [Fact]
        public async Task Watch_ConfirmsOnceTheLevelLeavesTheMaximum()
        {
            var firmware = new SimulatedOmen16Am2 { DownSlewPerSecond = 0.5 };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            controller.PendingHandoffConfirmation.Should().NotBeNull("the hand-off started at the ceiling level");

            (await delay.StepAsync(controller, 1)).Should().BeTrue();
            await WaitUntilFinished(controller);

            raised.Should().BeEmpty("the level came down: the release was accepted");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff, "nothing is re-asserted for a hand-off that works");
        }

        [Fact]
        public async Task Watch_RunningTemperature_IsNotMistakenForAFailedHandOff()
        {
            // At 71-95 °C under load the BIOS runs these fans near maximum by itself. Here the
            // release is accepted without effect, so the fans stay forced and only the
            // temperature stands between the watch and a report. (A release that works ends
            // the watch at its first sample: the hand-off's own SetFanLevel(20, 20) hint has
            // pulled the commanded level down by then, hot machine or not.)
            var firmware = new SimulatedOmen16Am2 { TemperatureC = 92, ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            var temperature = 92.0;
            controller.HandoffTemperatureProvider = () => temperature;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples * 2 + 2);

            raised.Should().BeEmpty("a hot machine at maximum is the BIOS doing its job");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff, "and nothing is written");
            controller.PendingHandoffConfirmation!.IsCompleted.Should().BeFalse("the watch keeps looking while the machine cools");

            // The load ends with the fans still forced: now it is a failed hand-off, and the
            // cool samples are counted from here - the hot ones above count for nothing.
            temperature = 58;
            firmware.TemperatureC = 58;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples);

            // The re-assert runs before the watch asks for its next sample.
            (await delay.WaitForSampleRequestAsync(controller)).Should().BeTrue();
            raised.Should().BeEmpty("the release is first asserted once more");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff + 1);

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples);
            await WaitUntilFinished(controller);

            raised.Should().Equal(("Auto", Ceiling));
        }

        [Fact]
        public async Task Watch_AHandOffThatWorks_IsConfirmedOnAHotMachineToo()
        {
            // Field log 2026-12-04 04:46: an accepted Auto hand-off read 43 four seconds later.
            // The hint moves the commanded level whatever the temperature, so the watch
            // confirms at its first sample and ends - before the BIOS curve has the level back.
            // The board's own slew (1.6/s) is slowed to the rate the first watch test uses:
            // the watch takes a starting read about 0.6 s after the release, and on a loaded
            // runner that read must not fall below the maximum band before the test steps in.
            var firmware = new SimulatedOmen16Am2 { TemperatureC = 92, DownSlewPerSecond = 0.5 };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 92;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            (await delay.StepAsync(controller, 1)).Should().BeTrue();

            await WaitUntilFinished(controller);

            raised.Should().BeEmpty("the level came down, so the release was accepted");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff);
        }

        [Fact]
        public async Task Watch_UnknownTemperature_IsNeverReported()
        {
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => -1;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples * 2 + 2);

            raised.Should().BeEmpty();
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff);
        }

        [Fact]
        public async Task Watch_CoolMachineStillAtMaximum_ReAssertsTheRelease_ThenReportsIt()
        {
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;
            var modesAfterHandoff = firmware.ModeCallsSnapshot.Count;
            var levelWritesAfterHandoff = firmware.LevelCallsSnapshot.Count;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples);

            // The re-assert runs before the watch asks for its next sample.
            (await delay.WaitForSampleRequestAsync(controller)).Should().BeTrue();
            raised.Should().BeEmpty("the release is first asserted once more");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff + 1);
            firmware.ModeCallsSnapshot.Skip(modesAfterHandoff).Should().Equal(HpWmiBios.FanMode.Default);
            firmware.LevelCallsSnapshot.Skip(levelWritesAfterHandoff).Should().Contain(((byte)20, (byte)20),
                "the same transition hint the Auto hand-off sends");

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples);
            await WaitUntilFinished(controller);

            raised.Should().Equal(("Auto", Ceiling));
        }

        [Fact]
        public async Task Watch_ReAssertedReleaseThatWorks_ConfirmsWithoutReporting()
        {
            // The first clear is accepted without effect; the second one releases the fans.
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = 2 };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples * 2);

            await WaitUntilFinished(controller);
            firmware.IsFansForced.Should().BeFalse("the re-asserted release worked");
            raised.Should().BeEmpty();
        }

        [Fact]
        public async Task Watch_IsCancelledByANewerSelection()
        {
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples - 1);

            // The user picks Max again while the watch is still counting.
            controller.ApplyPreset(MaxPreset).Should().BeTrue();

            await WaitUntilFinished(controller);
            raised.Should().BeEmpty("a watch must never report against a newer selection");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff);
            firmware.GetFanMax().Should().BeTrue("Max is what is selected now");
        }

        [Fact]
        public async Task Watch_IsCancelledByADirectWriteItIsToldAbout()
        {
            // FanVerificationService writes SetFanMax / SetFanLevel straight to WMI and says so.
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            controller.NoteExternalManualOverride();

            await WaitUntilFinished(controller);

            raised.Should().BeEmpty("the fans belong to whoever wrote them last");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff);
        }

        [Fact]
        public async Task Watch_EndsWhileAnotherWriterHoldsTheFans()
        {
            // Fan cleaning sets Max through WMI itself and holds the fans there on purpose. A fan
            // write lease (cleaning, guided verification, calibration) is what tells the rest of
            // the app to stand down; the watch honours it like the countdown keepalive does.
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.RestoreAutoControl().Should().BeTrue();
            var clearsAfterHandoff = firmware.MaxDisableCalls;

            controller.HandoffWatchSuspended = () => true;

            (await delay.StepAsync(controller, 1)).Should().BeTrue();
            await WaitUntilFinished(controller);

            raised.Should().BeEmpty("a release must not be re-asserted into another writer's steps");
            firmware.MaxDisableCalls.Should().Be(clearsAfterHandoff);
        }

        [Fact]
        public void Watch_IsOffForBoardsWithoutTheCapability()
        {
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware, confirmHandoffByLevel: false);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.RestoreAutoControl().Should().BeTrue();

            controller.PendingHandoffConfirmation.Should().BeNull();
        }

        [Fact]
        public void Watch_DoesNotStart_BelowTheMaximumLevel()
        {
            // Max switched off while the level was still climbing: nothing is left to confirm.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.ApplyPreset(MaxPreset).Should().BeTrue();
            firmware.Level.Should().BeLessThan(WmiFanController.HandoffStillAtMaxLevel);

            controller.ApplyPreset(AutoPreset).Should().BeTrue();

            controller.PendingHandoffConfirmation.Should().BeNull();
        }

        [Fact]
        public async Task Watch_QuietHandOff_ReportsQuietAndReAssertsTheCoolPolicyOnly()
        {
            var firmware = new SimulatedOmen16Am2 { ReleasesAfterMaxDisableCalls = int.MaxValue };
            var delay = new HandoffWatchStepper(firmware);
            using var controller = CreateController(firmware);
            var raised = Subscribe(controller);
            controller.HandoffTemperatureProvider = () => 55;
            controller.HandoffConfirmationDelay = delay.Delay;
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.SetPerformanceMode("Cool").Should().BeTrue();
            var modesAfterHandoff = firmware.ModeCallsSnapshot.Count;
            var levelWritesAfterHandoff = firmware.LevelCallsSnapshot.Count;

            await delay.StepAsync(controller, WmiFanController.HandoffConfirmSamples * 2);
            await WaitUntilFinished(controller);

            raised.Should().Equal(("Quiet", Ceiling));
            firmware.ModeCallsSnapshot.Skip(modesAfterHandoff).Should().Equal(HpWmiBios.FanMode.Cool);
            firmware.LevelCallsSnapshot.Skip(levelWritesAfterHandoff).Should().BeEmpty("a Quiet hand-off writes no level");
        }

        [Fact]
        public void Watch_DoesNotRunForASelectionThatOwnsTheLevelItself()
        {
            // A curve or a Performance policy may command maximum on purpose.
            var firmware = new SimulatedOmen16Am2();
            using var controller = CreateController(firmware);
            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);

            controller.ApplyPreset(new FanPreset
            {
                Name = "Field curve",
                Mode = FanMode.Manual,
                Curve = { new FanCurvePoint { TemperatureC = 40, FanPercent = 30 }, new FanCurvePoint { TemperatureC = 80, FanPercent = 80 } }
            }).Should().BeTrue();
            controller.PendingHandoffConfirmation.Should().BeNull("a curve owns its levels even though its policy is Default");

            controller.SetMaxFanSpeed(true).Should().BeTrue();
            firmware.Advance(20);
            controller.SetPerformanceMode("Performance").Should().BeTrue();
            controller.PendingHandoffConfirmation.Should().BeNull("a Performance policy is not second-guessed");
        }

        private static List<(string mode, int level)> Subscribe(WmiFanController controller)
        {
            var raised = new List<(string, int)>();
            controller.HandoffUnconfirmed += (mode, level) => raised.Add((mode, level));
            return raised;
        }

        private static async Task WaitUntilFinished(WmiFanController controller)
        {
            var task = controller.PendingHandoffConfirmation;
            task.Should().NotBeNull("a watch was started");
            var completed = await Task.WhenAny(task!, Task.Delay(TimeSpan.FromSeconds(10)));
            completed.Should().Be(task, "the watch must finish once its outcome is decided");
            await task!;
        }
    }

    /// <summary>
    /// Steps the controller's post-hand-off watch one sample at a time: each step advances the
    /// firmware clock and releases the sample the watch is waiting for.
    /// </summary>
    internal sealed class HandoffWatchStepper
    {
        private readonly SimulatedOmen16Am2 _firmware;
        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _waiting = new();

        public HandoffWatchStepper(SimulatedOmen16Am2 firmware)
        {
            _firmware = firmware;
        }

        public Task Delay(int milliseconds, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Enqueue(tcs);
            token.Register(() => tcs.TrySetCanceled());
            return tcs.Task;
        }

        /// <summary>
        /// Runs up to <paramref name="count"/> samples. False when the watch finished before it
        /// had asked for all of them.
        /// </summary>
        public async Task<bool> StepAsync(WmiFanController controller, int count, double secondsPerSample = 5)
        {
            for (var i = 0; i < count; i++)
            {
                if (!await WaitForSampleRequestAsync(controller))
                {
                    return false;
                }

                _waiting.TryDequeue(out var sample);
                _firmware.Advance(secondsPerSample);
                sample!.TrySetResult(true);
            }

            return true;
        }

        /// <summary>
        /// True once the watch asked for its next sample (everything the previous sample triggered
        /// has run by then); false when it finished instead.
        /// </summary>
        public async Task<bool> WaitForSampleRequestAsync(WmiFanController controller)
        {
            var deadline = Stopwatch.StartNew();
            while (_waiting.IsEmpty)
            {
                var watch = controller.PendingHandoffConfirmation;
                if (watch != null && watch.IsCompleted)
                {
                    return false;
                }

                if (deadline.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("the hand-off watch neither asked for its next sample nor finished");
                }

                await Task.Delay(15);
            }

            return true;
        }
    }

    /// <summary>
    /// 8F1C firmware model (OMEN 16-am2xxx, BIOS F.06).
    ///
    /// Observed, with the field-log line each rule comes from:
    ///  - levels run 0-55, percent = level x 100 / 55 ("Fan speed set to 40% (Level: 22)",
    ///    2026-11-27 20:54:08);
    ///  - GetFanLevel answers with the level the firmware commands now, not a tachometer. Under
    ///    Max it ramps - 37 at +7 s, 47 at +11 s, 50 at +15 s, then stays (2026-11-27 18:41:31) -
    ///    and it does not simply hold the last write: 33 was written at 18:41:11 and read back
    ///    28 after 7 s, then 16;
    ///  - after an accepted Max → Auto hand-off the level still read 43 after 4.4 s
    ///    (2026-12-04 04:46:21.98 → 04:46:26.41) and was below 40 by 17 s (04:45:51.04 →
    ///    04:46:08). Modelled as a slew of 1.6 levels per second toward the BIOS curve;
    ///  - every command is accepted, the Max flag reads clear in auto, RPM is not answered.
    ///
    /// Stand-ins, not observations: the BIOS auto curve against temperature (20 below 60 °C,
    /// the ceiling from 90 °C), the 10 s hold of a written level, and every fault knob.
    ///
    /// Time is real (the controller's own sleeps are waited for) plus an offset the tests add,
    /// so a sample sequence looks like the one in the log.
    /// </summary>
    internal sealed class SimulatedOmen16Am2 : IHpWmiBios
    {
        public const byte BiosIdleLevel = 20;
        public const byte CeilingLevel = 50;
        private const double ManualHoldSeconds = 10;
        private const double UpSlewPerSecond = 2.7;
        private const double UpSlewNearCeilingPerSecond = 0.8;

        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<(string call, double at)> _calls = new();
        private readonly List<bool> _setFanMaxCalls = new();
        private readonly List<(byte fan1, byte fan2)> _levelCalls = new();
        private readonly List<HpWmiBios.FanMode> _modeCalls = new();
        private double _offsetSeconds;
        private double _updatedUntilSeconds;
        private double _level = BiosIdleLevel;
        private bool _flag;
        private bool _fansForced;
        private byte? _manualTarget;
        private double _manualTargetUntil = -1;
        private double _lastMaxReleaseAt = -1;
        private int _maxEnableCalls;
        private int _maxDisableCalls;
        private int _levelReadCalls;

        public SimulatedOmen16Am2()
        {
            _updatedUntilSeconds = Now;
        }

        public double TemperatureC { get; set; } = 55;
        public double DownSlewPerSecond { get; set; } = 1.6;

        /// <summary>The board does not answer 0x26 (other V1 boards; not seen on 8F1C).</summary>
        public bool FlagReadable { get; set; } = true;

        /// <summary>The board answers GetFanLevel; false models one that gives no fan readback at all.</summary>
        public bool LevelReadbackAvailable { get; set; } = true;

        /// <summary>The next N GetFanLevel calls answer nothing (a transient read failure).</summary>
        public int LevelReadbackNullsToAnswer { get; set; }

        /// <summary>A fixed level the board answers GetFanLevel with, ignoring its own state (fans that stop following Max).</summary>
        public byte? ForcedLevelReadback { get; set; }

        /// <summary>1-based GetFanLevel call numbers that answer nothing (a readback that drops out mid-way).</summary>
        public int[] LevelReadbackNullOnCallNumbers { get; set; } = Array.Empty<int>();
        private int _levelReadbackCallsMade;

        /// <summary>Hypothesis: SetFanMax(false) is accepted and the flag stays set.</summary>
        public bool LatchSurvivesClear { get; set; }

        /// <summary>Hypothesis: a policy write sets the Max flag again, until the next clear.</summary>
        public bool LatchReturnsOnPolicyWrite { get; set; }

        /// <summary>Hypothesis: after a policy write the flag is set and stays set whatever is sent.</summary>
        public bool LatchSticksAfterPolicyWrite { get; set; }
        private bool _latchStuck;

        /// <summary>Hypothesis: level writes return false.</summary>
        public bool RejectLevelWrites { get; set; }

        /// <summary>Hypothesis: another board - Max and level writes change nothing.</summary>
        public bool MaxAcceptedWithoutEffect { get; set; }

        /// <summary>Hypothesis: another board - level writes are ignored.</summary>
        public bool LevelWritesIgnored { get; set; }

        /// <summary>
        /// Hypothesis: a release that is accepted without effect. The fans stay forced until
        /// this many SetFanMax(false) calls were made; 1 is the observed board.
        /// </summary>
        public int ReleasesAfterMaxDisableCalls { get; set; } = 1;

        public int MaxEnableCalls { get { lock (_gate) { return _maxEnableCalls; } } }
        public int MaxDisableCalls { get { lock (_gate) { return _maxDisableCalls; } } }
        public int LevelReadCalls { get { lock (_gate) { return _levelReadCalls; } } }
        public int CallCount { get { lock (_gate) { return _calls.Count; } } }
        public bool IsFansForced { get { lock (_gate) { return _fansForced; } } }
        public int Level { get { lock (_gate) { Update(); return (int)Math.Round(_level); } } }
        public double SecondsSinceLastMaxRelease { get { lock (_gate) { return _lastMaxReleaseAt < 0 ? 0 : Now - _lastMaxReleaseAt; } } }
        public List<bool> SetFanMaxCallsSnapshot { get { lock (_gate) { return new List<bool>(_setFanMaxCalls); } } }
        public List<(byte fan1, byte fan2)> LevelCallsSnapshot { get { lock (_gate) { return new List<(byte, byte)>(_levelCalls); } } }
        public List<HpWmiBios.FanMode> ModeCallsSnapshot { get { lock (_gate) { return new List<HpWmiBios.FanMode>(_modeCalls); } } }
        public List<string> CallNamesSnapshot { get { lock (_gate) { return _calls.Select(c => c.call).ToList(); } } }

        public void ClearCallLog()
        {
            lock (_gate)
            {
                _calls.Clear();
            }
        }

        public void Advance(double seconds)
        {
            lock (_gate)
            {
                Update();
                _offsetSeconds += seconds;
                Update();
            }
        }

        /// <summary>Makes the firmware clock read zero now, so "seconds since x" can be measured from here.</summary>
        public void RestartClock()
        {
            lock (_gate)
            {
                Update();
                _offsetSeconds -= Now;
                _updatedUntilSeconds = 0;
            }
        }

        private double Now => _clock.Elapsed.TotalSeconds + _offsetSeconds;

        private void Record(string call)
        {
            _calls.Add((call, Now));
        }

        private void Update()
        {
            var now = Now;
            var target = TargetAt(now);
            while (_updatedUntilSeconds < now - 1e-9)
            {
                var step = Math.Min(0.1, now - _updatedUntilSeconds);
                double slew;
                if (target > _level)
                {
                    slew = _level < 44 ? UpSlewPerSecond : UpSlewNearCeilingPerSecond;
                }
                else if (target < _level)
                {
                    slew = DownSlewPerSecond;
                }
                else
                {
                    // At the target, or pinned by a knob: no motion from here on.
                    break;
                }

                if (slew <= 0)
                {
                    break;
                }

                _updatedUntilSeconds += step;
                _level = target > _level ? Math.Min(target, _level + slew * step) : Math.Max(target, _level - slew * step);
            }

            // The clock always moves on. Time spent at a target must not stay pending: it would
            // be replayed later under whichever target comes next.
            _updatedUntilSeconds = now;
        }

        private int TargetAt(double now)
        {
            if (_fansForced)
            {
                return CeilingLevel;
            }

            if (_manualTarget.HasValue && now < _manualTargetUntil)
            {
                return _manualTarget.Value;
            }

            return BiosCurve();
        }

        private int BiosCurve()
        {
            if (TemperatureC <= 60)
            {
                return BiosIdleLevel;
            }

            if (TemperatureC >= 90)
            {
                return CeilingLevel;
            }

            return (int)Math.Round(BiosIdleLevel + (TemperatureC - 60) / 30.0 * (CeilingLevel - BiosIdleLevel));
        }

        public bool IsAvailable => true;
        public string Status => "simulated 8F1C";
        public HpWmiBios.ThermalPolicyVersion ThermalPolicy => HpWmiBios.ThermalPolicyVersion.V1;
        public int FanCount => 2;
        public int MaxFanLevel => 55;

        public (int fan1Rpm, int fan2Rpm)? GetFanRpmDirect()
        {
            lock (_gate)
            {
                Record("GetFanRpmDirect");
                return null;
            }
        }

        public (byte fan1, byte fan2)? GetFanLevel()
        {
            lock (_gate)
            {
                Record("GetFanLevel");
                _levelReadbackCallsMade++;
                if (!LevelReadbackAvailable)
                {
                    return null;
                }
                if (LevelReadbackNullsToAnswer > 0)
                {
                    LevelReadbackNullsToAnswer--;
                    return null;
                }
                if (Array.IndexOf(LevelReadbackNullOnCallNumbers, _levelReadbackCallsMade) >= 0)
                {
                    return null;
                }
                if (ForcedLevelReadback.HasValue)
                {
                    _levelReadCalls++;
                    return (ForcedLevelReadback.Value, ForcedLevelReadback.Value);
                }
                _levelReadCalls++;
                Update();
                var level = (byte)Math.Round(_level);
                return (level, level);
            }
        }

        public bool? GetFanMax()
        {
            lock (_gate)
            {
                Record("GetFanMax");
                return FlagReadable ? _flag : null;
            }
        }

        public bool SetFanMax(bool enabled)
        {
            lock (_gate)
            {
                Record(enabled ? "SetFanMax(true)" : "SetFanMax(false)");
                _setFanMaxCalls.Add(enabled);
                if (enabled)
                {
                    _maxEnableCalls++;
                    _flag = true;
                    _latchStuck = false;
                    _fansForced = !MaxAcceptedWithoutEffect;
                }
                else
                {
                    _maxDisableCalls++;
                    _lastMaxReleaseAt = Now;
                    if (!LatchSurvivesClear && !_latchStuck)
                    {
                        _flag = false;
                    }

                    if (_maxDisableCalls >= ReleasesAfterMaxDisableCalls)
                    {
                        _fansForced = false;
                    }
                }

                return true;
            }
        }

        public bool SetFanLevel(byte fan1, byte fan2)
        {
            lock (_gate)
            {
                Record($"SetFanLevel({fan1},{fan2})");
                _levelCalls.Add((fan1, fan2));
                if (RejectLevelWrites)
                {
                    return false;
                }

                if (LevelWritesIgnored)
                {
                    return true;
                }

                if (fan1 == 0 && fan2 == 0)
                {
                    // V1: zero hands the level back to the BIOS.
                    _manualTarget = null;
                    return true;
                }

                _manualTarget = Math.Min(Math.Max(fan1, fan2), (byte)MaxFanLevel);
                _manualTargetUntil = Now + ManualHoldSeconds;
                return true;
            }
        }

        public bool SetFanMode(HpWmiBios.FanMode mode)
        {
            lock (_gate)
            {
                Record($"SetFanMode({mode})");
                _modeCalls.Add(mode);
                if (LatchReturnsOnPolicyWrite)
                {
                    _flag = true;
                }

                if (LatchSticksAfterPolicyWrite)
                {
                    _flag = true;
                    _latchStuck = true;
                }

                return true;
            }
        }

        public double? GetTemperature() => TemperatureC;
        public double? GetGpuTemperature() => TemperatureC - 5;

        public void ExtendFanCountdown()
        {
            lock (_gate)
            {
                Record("ExtendFanCountdown");
                _manualTargetUntil = Now + ManualHoldSeconds;
            }
        }

        public (bool customTgp, bool ppab, int dState)? GetGpuPower() => null;
        public bool SetGpuPower(HpWmiBios.GpuPowerLevel level) => true;
        public HpWmiBios.GpuMode? GetGpuMode() => null;
        public void Dispose() { }
    }
}
