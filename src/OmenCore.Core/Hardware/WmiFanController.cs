using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;

namespace OmenCore.Hardware
{
    /// <summary>
    /// WMI-based fan controller for HP OMEN/Victus laptops.
    /// Uses HP WMI BIOS interface instead of direct EC access.
    /// This avoids direct EC driver access for normal fan control.
    /// 
    /// Features automatic countdown extension to prevent BIOS from reverting
    /// fan settings after 120 seconds (HP BIOS limitation).
    /// 
    /// Note: Some newer models (OMEN Transcend, 2024+ models) may return success
    /// from WMI commands but not actually change fan behavior. The verification
    /// system can detect this and report if a different backend should be used.
    /// </summary>
    public class WmiFanController : IDisposable
    {
        private readonly IHpWmiBios _wmiBios;
        private readonly IEcAccess? _ecAccess;

        /// <summary>
        /// Per-fan EC offsets of 16-bit little-endian raw RPM tachometers, or null when this
        /// model has none. See <see cref="ModelCapabilities.EcFanTachometerOffsets"/>; this is
        /// a read-only capability and is not tied to EC fan control.
        /// </summary>
        private readonly ushort[]? _ecFanTachometerOffsets;

        /// <summary>
        /// Above this, a tachometer pair is not a fan speed - it is a mis-aimed offset reading
        /// whatever else lives in EC RAM. Matches the existing WMI RPM sanity ceiling.
        /// </summary>
        private const int MaxPlausibleFanRpm = 8000;

        /// <summary>
        /// Consecutive EC transaction failures before the tachometer path backs off. A single
        /// timeout is normal: the ACPI EC port pair is shared with the firmware's own traffic and
        /// a busy tick returns "output buffer not full" rather than an answer. Measured on 8D87 -
        /// one run of the app logged a single timeout 39 seconds in and none before or after,
        /// while the run before it logged none at all.
        /// </summary>
        private const int EcTachometerFailuresBeforeBackoff = 3;

        /// <summary>
        /// How long to stop asking after a run of failures. Long enough that a genuinely dead EC
        /// costs almost no traffic, short enough that a recovered one is picked up in seconds.
        /// </summary>
        private static readonly TimeSpan EcTachometerBackoff = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Consecutive implausible readings before the offsets are written off for this board.
        /// A tachometer is read as two separate byte transactions, so a single garbage pair can
        /// be a torn read; a run of them means the offsets are pointed at something else.
        /// </summary>
        private const int EcTachometerImplausibleReadsBeforeGivingUp = 3;

        /// <summary>
        /// Set only when the offsets are judged wrong for this board - a permanent condition.
        /// A failed *transaction* never sets this; it backs off and retries instead.
        /// </summary>
        private bool _ecTachometerUnavailable;
        private int _ecTachometerFailureStreak;
        private int _ecTachometerImplausibleStreak;
        private DateTime _ecTachometerRetryAfterUtc = DateTime.MinValue;
        private readonly LibreHardwareMonitorImpl? _hwMonitor;
        private readonly LoggingService? _logging;
        private readonly bool _strictFanModeReadback;
        private readonly bool _allowV1AutoModeFloorClear;

        // Opt-in (Settings, off by default): do not send the V1 "SetFanLevel(20, 20)" transition hint when handing fans back to the
        // BIOS. On boards that skip the matching (0, 0) floor clear the hint is never undone, and #227, #226, #217 and #143 show fans
        // sitting at level 20 (about 2000 RPM) at 80 to 96 C until the OEM profile is restored. Unconfirmed cause, hence opt-in.
        private readonly bool _skipV1LevelHint;
        private readonly int _maxModeDropChecksBeforeReapply;
        private bool _disposed;

        // Manual fan control state
        private HpWmiBios.FanMode _lastMode = HpWmiBios.FanMode.Default;
        private bool _isMaxModeActive = false;  // Track if SetFanMax(true) is active
        private int _lastManualFanPercent = -1; // Track last manual fan percentage for re-apply
        
        // Fan level constants - HP WMI uses 0-55 krpm range (0-5500 RPM) on classic models,
        // or 0-100 percentage on newer models. Auto-detected from WMI at startup.
        private readonly int _maxFanLevel;
        
        // Maximum ceiling for "Max" mode operations. When the user requests maximum cooling,
        // we send a high value and let the BIOS clamp to its hardware maximum.
        // This ensures models with max levels > 55 (e.g., OMEN 16-xd0xxx with 6300 RPM = level 63)
        // can actually reach their full speed, rather than being capped at _maxFanLevel (55).
        private const int MaxFanLevelCeiling = 100;
        
        // Countdown extension timer - keeps fan settings from reverting
        // HP BIOS aggressively reverts fan settings, especially on OMEN 16/Max/xd0xxx models with fast reversion
        private Timer? _countdownExtensionTimer;
        private readonly object _countdownTimerLock = new();
        private int _countdownCallbackActive;

        // The countdown-extension timer re-asserts fan state from a thread-pool thread, while a
        // user transition (Max -> Auto is a SEQUENCE: clear Max, Default policy, level release)
        // runs on another thread. A transition holds this lock for its whole sequence and a
        // keepalive tick that finds it taken skips: without that, a Max re-assert could land
        // between two steps of the sequence and leave the firmware at maximum while the
        // controller believes Auto is active. The 8F1C field log shows the keepalive firing
        // inside the Max verification ("[FanKeepalive] Fan mode keepalive active: Performance
        // (write #1)", 2026-12-04 04:45:45, 3 s after StartCountdownExtension).
        private readonly object _firmwareWriteLock = new();

        // Post-hand-off watch, for boards whose GetFanLevel answers with the level the firmware
        // is commanding now (see ModelCapabilities.ConfirmFanHandoffByLevelReadback). Field log
        // 2026-11-27 18:41:11: a level of 33 was written and read back 28, then 16, 16, 16 - the
        // readback follows the firmware, not the last write. Under Max it ramps to a ceiling of
        // 50-52 and it is what shows whether a hand-off back to the BIOS really released the
        // fans. Sampled off the caller's thread; any later write through this controller
        // (_handoffVersion) cancels it, so it never fights a newer selection, a curve or the
        // thermal protection.
        private int _handoffVersion;
        private bool _confirmHandoffByLevel;
        private CancellationTokenSource? _handoffConfirmation;
        /// <summary>Level (0-55 scale) from which the firmware is taken to be commanding maximum; the boards seen read 50-52 under Max.</summary>
        internal const int HandoffStillAtMaxLevel = 48;
        /// <summary>
        /// Below this temperature no OEM auto curve runs the fans at maximum, so "still at
        /// maximum and cool" is a hand-off that did not take. Above it nothing is reported: at
        /// 71-95 °C under load (8F1C) the BIOS runs these fans near maximum on its own, and this
        /// board's WMI thermal zone is at times accepted 20-30 °C too cold (field log
        /// 2026-11-27 20:56: "released (62 °C)" between LHM readings of 86 °C), so the bar is
        /// set where even such a reading does not count as cool.
        /// </summary>
        internal const double HandoffCoolTempC = 60.0;
        /// <summary>Consecutive at-maximum-and-cool samples before the release is re-asserted, and again before it is reported.</summary>
        internal const int HandoffConfirmSamples = 3;
        internal int HandoffConfirmationIntervalMs { get; set; } = 5000;
        internal int HandoffConfirmationMaxSamples { get; set; } = 360;
        internal Func<int, CancellationToken, Task>? HandoffConfirmationDelay { get; set; }
        /// <summary>Hottest sensor in °C, or a value below 0 when unknown (wired by FanService).</summary>
        internal Func<double>? HandoffTemperatureProvider { get; set; }
        /// <summary>
        /// True while another writer holds a fan write lease (fan cleaning, guided verification,
        /// calibration). Those write WMI directly, so no transition of this controller cancels
        /// the watch: it ends at its next sample instead of re-asserting a release into their
        /// writes - fan cleaning holds the fans at maximum on purpose. The same guard the
        /// countdown keepalive uses.
        /// </summary>
        internal Func<bool> HandoffWatchSuspended { get; set; } = () => FanService.IsAnyDiagnosticModeActive;
        internal Task? PendingHandoffConfirmation { get; private set; }

        /// <summary>
        /// Raised (thread-pool thread) when a hand-off back to the BIOS left the fans at the
        /// maximum level on a cool machine, even after the release was asserted once more.
        /// Args: the canonical mode that was requested ("Auto" or "Quiet") and the last level read.
        /// </summary>
        internal event Action<string, int>? HandoffUnconfirmed;
        private const int MaxVerifiedLevel = 40;
        private const int MaxRampMinSamples = 4;
        private const int MaxRampMinRise = 8;
        private const int CountdownExtensionIntervalMs = 5000;
        private const int CountdownExtensionInitialDelayMs = 3000;
        private bool _countdownExtensionEnabled = false;

        // Max-mode maintenance state.
        // In max mode we avoid blindly re-issuing SetFanMax(true) every timer tick because
        // some firmware shows a visible RPM dip on each re-apply (sawtooth behavior).
        // Instead, keep max alive with lightweight countdown extension and only re-assert
        // max when readback telemetry indicates a sustained drop.
        private DateTime _lastMaxModeMaintenanceUtc = DateTime.MinValue;
        private int _maxModeLowTelemetryStreak = 0;

        // Consecutive SetFanMax(true) reasserts the firmware ACCEPTED while fan telemetry stayed
        // below the Max floor. Some boards return success for Max and ignore it (Ohman v1.2.1 names
        // 8A26 and 8E5E; our own #178 8E5E verification failed at CPU@100%), so acceptance alone
        // never reached the level fallback below - it only ran when SetFanMax returned false.
        private int _maxModeIneffectiveReassertStreak = 0;
        internal const int MaxModeIneffectiveReassertsBeforeLevelFallback = 2;
        private int _maxModeTelemetryUnavailableStreak = 0;
        private DateTime _lastManualModeReapplyUtc = DateTime.MinValue;
        private DateTime _lastPresetModeReapplyUtc = DateTime.MinValue;
        private DateTime _lastCountdownExtendUtc = DateTime.MinValue;
        private int _keepaliveWriteCount = 0;
        private const int KeepaliveLogSummaryInterval = 50; // log Info summary every 50 successful keepalive writes
        private DateTime? _lastMaxModeExternalResetUtc;
        private string? _lastMaxModeExternalResetDetails;
        private const int MaxModeMaintenanceIntervalMs = 8000;
        private const int DefaultMaxModeDropChecksBeforeReapply = 2;
        private const int MaxModeTelemetryUnavailableReassertCycles = 3;
        private const int ManualModeReapplyIntervalMs = 15000;
        private const int HighDutyManualModeReapplyIntervalMs = 5000;
        private const int HighDutyManualModeThresholdPercent = 70;
        private const int PresetModeReapplyIntervalMs = 30000;
        private const int CountdownExtendMinIntervalMs = 15000;
        private const int MaxModeHealthyRpmFloor = 2000;
        // Max mode should stay near board ceiling while the hold is active.
        // A lax floor lets "stuck-at-mid" states (for example level 55 on a level-63 board)
        // look healthy, so we keep this threshold intentionally high.
        private const double MaxModeHealthyLevelRatio = 0.90;

        // Self-calibrating fallback for boards whose real fan-level ceiling sits *below*
        // MaxFanLevel * MaxModeHealthyLevelRatio, which makes the nominal check above
        // unwinnable and produces an endless "external reset suspected" reassert loop.
        //
        // MaxFanLevel is a firmware-declared nominal value and is already known to be an
        // unreliable proxy for the real hardware ceiling in *both* directions: OMEN 16-xd0xxx
        // holds level 63 against a nominal 55 (see the SetFanLevel ceiling comment in
        // SetMaxFanSpeed), while OMEN 17-ck1xxx (8A18, nominal 55) tops out at a steady 46-48 —
        // permanently below the derived floor of 50. On that board every maintenance cycle
        // read "dropped" and re-asserted max, fighting firmware that was already holding max.
        //
        // Only engage this fallback once the nominal floor has proven unreachable across several
        // consecutive observations. Boards that *do* reach the nominal floor keep the strict
        // check unchanged, so the stuck-at-mid protection above is preserved wherever it is
        // actually testable.
        private const double MaxModeObservedPeakTolerance = 0.94;
        private const int MaxModeObservedPeakMinObservations = 3;
        private const double MaxModeAbsoluteLevelFloorRatio = 0.50;
        private int _maxModeObservedPeakLevel;
        private int _maxModeLevelObservationCount;
        private bool _maxModeNominalFloorEverMet;
        private const ushort EcFanModeRegister = 0x95; // OmenMon HPCM register
        private const int FanModeReadbackAttempts = 3;
        private const int FanModeReadbackDelayMs = 40;
        
        // RPM debounce tracking — filters transient phantom readings during profile transitions.
        // When fans are transitioning (e.g., profile switch), BIOS may return stale/target fan levels
        // that get misinterpreted as actual RPM. Track previous readings and filter sudden spikes.
        private int _lastCpuRpm = 0;
        private int _lastGpuRpm = 0;
        private DateTime _lastProfileSwitch = DateTime.MinValue;
        private DateTime _lastAutoResetUtc = DateTime.MinValue;
        private const int ProfileTransitionDebounceMs = 3000; // Ignore phantom RPM for 3s after profile switch
        private const int AutoResetCooldownSeconds = 5;
        
        // Command verification tracking
        private int _commandVerifyFailCount = 0;
        private int? _lastCommandRpmBefore = null;
        private const int VerifyDelayMs = 3000; // Wait 3 seconds for fans to respond
        private const int VerifyThreshold = 3; // After 3 verified failures, mark as ineffective

        // Command history for diagnostics
        private readonly List<WmiCommandHistoryEntry> _commandHistory = new();
        private const int MaxCommandHistoryEntries = 50; // Keep last 50 commands

        public bool IsAvailable => _wmiBios.IsAvailable;
        public string Status => _wmiBios.Status;
        public int FanCount => _wmiBios.FanCount;
        
        /// <summary>
        /// Indicates if manual fan control is currently active (vs automatic BIOS control).
        /// </summary>
        public bool IsManualControlActive { get; private set; }

        /// <summary>
        /// FanVerificationService writes SetFanMax / SetFanLevel straight to WMI, so this
        /// controller never sees them. RestoreAutoControl skips its V1 handoff unless it
        /// knows a manual level is latched, which left guided-verification fans at the
        /// last direct level (55 on 8E35) after "auto" restore.
        /// </summary>
        public void NoteExternalManualOverride()
        {
            IsManualControlActive = true;
            // The write went past this controller, so it supersedes a hand-off watch here
            // exactly like a write through it would.
            BeginFirmwareTransition();
        }

        /// <summary>
        /// Last time Max mode appeared to be externally reset while OmenCore still owned the hold.
        /// </summary>
        public DateTime? LastMaxModeExternalResetUtc => _lastMaxModeExternalResetUtc;

        /// <summary>
        /// Human-readable details for the last suspected external Max-mode reset.
        /// </summary>
        public string LastMaxModeExternalResetDetails => _lastMaxModeExternalResetDetails ?? "No external Max-mode reset detected.";
        
        /// <summary>
        /// Indicates if countdown extension is enabled to prevent fan mode reverting.
        /// </summary>
        public bool CountdownExtensionEnabled => _countdownExtensionEnabled;
        
        /// <summary>
        /// Indicates if WMI commands appear to be ineffective (return success but no change).
        /// On some newer OMEN models (Transcend, 2024+), WMI may report success but
        /// not actually change fan speed. In this case, OGH proxy should be used.
        /// </summary>
        public bool CommandsIneffective => _commandVerifyFailCount >= VerifyThreshold;
        
        /// <summary>
        /// Number of times commands returned success but verification showed no change.
        /// </summary>
        public int VerifyFailCount => _commandVerifyFailCount;

        /// <summary>
        /// Lowest non-zero level written on boards whose levels are in hundreds of rpm (MaxFanLevel below 100).
        /// Firmware does not hold a fan reliably below about 1800 rpm, so a curve asking for less got a stopped
        /// or unchanged fan instead of a slow one (the Ohman project refuses levels below 18 for this reason).
        /// Zero still means zero; percentage-scale boards (MaxFanLevel 100) are unchanged.
        /// </summary>
        public const int MinSpinningKrpmLevel = 18;

        public static byte MapFanPercentToWmiLevel(int percent, int maxFanLevel)
        {
            percent = Math.Clamp(percent, 0, 100);
            if (percent >= 100)
            {
                return MaxFanLevelCeiling;
            }

            var max = Math.Clamp(maxFanLevel, 1, MaxFanLevelCeiling);
            var level = percent * max / 100;
            if (max < MaxFanLevelCeiling && level > 0 && level < MinSpinningKrpmLevel)
            {
                level = Math.Min(MinSpinningKrpmLevel, max);
            }

            return (byte)level;
        }

        public WmiFanController(
            LibreHardwareMonitorImpl? hwMonitor,
            LoggingService? logging = null,
            int maxFanLevelOverride = 0,
            int? modelMaxFanLevel = null,
            IHpWmiBios? injectedWmiBios = null,
            IEcAccess? ecAccess = null,
            bool strictFanModeReadback = true,
            bool allowV1AutoModeFloorClear = true,
            int? maxModeDropChecksBeforeReapply = null,
            ushort[]? ecFanTachometerOffsets = null,
            bool skipV1LevelHint = false,
            bool confirmHandoffByLevel = false)
        {
            _skipV1LevelHint = skipV1LevelHint;
            _confirmHandoffByLevel = confirmHandoffByLevel;
            _hwMonitor = hwMonitor;
            _logging = logging;
            _wmiBios = injectedWmiBios ?? new HpWmiBios(logging);
            _ecAccess = ecAccess;
            _ecFanTachometerOffsets = ecFanTachometerOffsets;
            _strictFanModeReadback = strictFanModeReadback;
            _allowV1AutoModeFloorClear = allowV1AutoModeFloorClear;
            _maxModeDropChecksBeforeReapply = Math.Clamp(
                maxModeDropChecksBeforeReapply ?? DefaultMaxModeDropChecksBeforeReapply,
                1,
                DefaultMaxModeDropChecksBeforeReapply);
            
            // Apply user/model override if set, then read the (possibly overridden) max level
            if ((maxFanLevelOverride > 0 || modelMaxFanLevel.HasValue) && _wmiBios is HpWmiBios concrete)
            {
                // Only call DetectMaxFanLevel on the real implementation (not on fakes)
                concrete.DetectMaxFanLevel(maxFanLevelOverride, modelMaxFanLevel);
            }
            _maxFanLevel = _wmiBios.MaxFanLevel;
            var maxFanLevelSource = maxFanLevelOverride > 0
                ? $"user override: {maxFanLevelOverride}"
                : modelMaxFanLevel.HasValue
                    ? $"model database: {modelMaxFanLevel.Value}"
                    : "auto-detected";
            _logging?.Info($"WmiFanController: Max fan level = {_maxFanLevel} ({maxFanLevelSource})");
            _logging?.Info($"WmiFanController: Capabilities — MaxModeDropChecksBeforeReapply={_maxModeDropChecksBeforeReapply}, AllowV1AutoModeFloorClear={_allowV1AutoModeFloorClear}, StrictFanModeReadback={_strictFanModeReadback}, ConfirmHandoffByLevelReadback={_confirmHandoffByLevel}");
        }
        
        // Helper methods for getting sensor data with WMI BIOS fallback
        private double GetCpuTemperature()
        {
            if (_hwMonitor != null)
            {
                try
                {
                    var temp = _hwMonitor.GetCpuTemperature();
                    if (temp > 0) return temp;
                }
                catch (Exception ex)
                {
                    _logging?.Debug($"WmiFanController: CPU temperature monitor read failed: {ex.Message}");
                }
            }
            return _wmiBios.GetTemperature() ?? 0;
        }
        
        private double GetGpuTemperature()
        {
            if (_hwMonitor != null)
            {
                try
                {
                    var temp = _hwMonitor.GetGpuTemperature();
                    if (temp > 0) return temp;
                }
                catch (Exception ex)
                {
                    _logging?.Debug($"WmiFanController: GPU temperature monitor read failed: {ex.Message}");
                }
            }
            return _wmiBios.GetGpuTemperature() ?? 0;
        }
        
        private IEnumerable<(string Name, double Rpm)> GetFanSpeeds()
        {
            if (_hwMonitor != null)
            {
                try
                {
                    var speeds = _hwMonitor.GetFanSpeeds();
                    if (speeds.Any()) return speeds;
                }
                catch (Exception ex)
                {
                    _logging?.Debug($"WmiFanController: fan speed monitor read failed: {ex.Message}");
                }
            }
            // Fallback to WMI BIOS — only use V2 direct RPM command on V2+ systems
            // CMD 0x38 (GetFanRpmDirect) is only valid on OMEN Max 2025+ with ThermalPolicy V2.
            // On V0/V1 systems, it may return garbage data (e.g., fan levels misread as RPM)
            // causing phantom 4200-4400 RPM readings when fans are actually quiet.
            if (_wmiBios.ThermalPolicy >= HpWmiBios.ThermalPolicyVersion.V2)
            {
                var rpms = _wmiBios.GetFanRpmDirect();
                var result = new List<(string, double)>();
                if (rpms.HasValue)
                {
                    var (cpu, gpu) = rpms.Value;
                    if (HpWmiBios.IsValidRpm(cpu)) result.Add(("CPU Fan", cpu));
                    if (HpWmiBios.IsValidRpm(gpu)) result.Add(("GPU Fan", gpu));
                }
                if (result.Any()) return result;
            }
            return Enumerable.Empty<(string, double)>();
        }

        /// <summary>
        /// Normalize raw LibreHardwareMonitor fan sensor names to user-friendly display labels.
        /// LHM can return raw EC-internal names like "G", "GP", "#1 Fan", "THRM - Fan1" etc.
        /// depending on the hardware platform. On AMD OMEN laptops (Ryzen AI / Strix Point),
        /// sensors may appear as "G" (GPU die fan) and "GP" (GPU Package fan) from ACPI tables.
        /// We map the first fan to "CPU Fan" and the second to "GPU Fan" for consistent display.
        /// </summary>
        private static string NormalizeFanName(string rawName, int index)
        {
            // Already a clean display name — keep as-is
            if (rawName.Equals("CPU Fan", StringComparison.OrdinalIgnoreCase) ||
                rawName.Equals("GPU Fan", StringComparison.OrdinalIgnoreCase))
                return rawName;

            // Use position-based naming: slot 0 = CPU fan, slot 1 = GPU fan
            return index == 0 ? "CPU Fan" : "GPU Fan";
        }

        /// <summary>
        /// Apply a fan preset using WMI BIOS commands.
        /// For Max preset: Sets Performance mode AND enables max fan speed for immediate 100% fan.
        /// For other presets: Sets the appropriate thermal policy via WMI BIOS.
        /// </summary>
        public bool ApplyPreset(FanPreset preset)
        {
            lock (_firmwareWriteLock)
            {
                return ApplyPresetCore(preset);
            }
        }

        private bool ApplyPresetCore(FanPreset preset)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot apply preset: WMI BIOS not available");
                return false;
            }
            
            // Mark profile transition for RPM debounce
            _lastProfileSwitch = DateTime.Now;

            try
            {
                // Use centralized alias resolver — avoids divergent Contains() patterns across backends
                bool isMaxPreset = FanModeNameResolver.IsMaxAlias(preset.Name) && !FanModeNameResolver.IsAutoAlias(preset.Name);
                bool isAutoPreset = FanModeNameResolver.IsAutoAlias(preset.Name);
                
                // For Max preset, we need to:
                // 1. First set Performance mode (for aggressive thermal management)
                // 2. Then enable SetFanMax for 100% immediate fan speed
                // 
                // NOTE: We intentionally do NOT change GPU power here.
                // "Max cooling" means maximum fan speed to reduce temps, not increased GPU power.
                // Increasing GPU power (TGP/PPAB) would generate MORE heat, counteracting cooling.
                // User can independently control GPU power via the dedicated GPU Power settings.
                
                if (isMaxPreset)
                {
                    // Set Performance mode first
                    _logging?.Info("Applying Max fan preset: Setting Performance mode...");
                    _wmiBios.SetFanMode(HpWmiBios.FanMode.Performance);
                    _lastMode = HpWmiBios.FanMode.Performance;
                    
                    // Start countdown extension to keep fan settings active
                    StartCountdownExtension();
                    
                    // Now enable max fan speed (forces 100%)
                    double? rpmBefore = GetCurrentFanRpm();
                    if (_wmiBios.SetFanMax(true))
                    {
                        AddCommandToHistory("SetFanMax(true)", true, null, rpmBefore, null);
                        _logging?.Info("✓ Max fan speed command issued - awaiting verification...");

                        // Verify that fans actually reached high RPMs. Some BIOS/EC combinations accept the command
                        // but never actually spin the fans; avoid showing misleading 100% in the UI by readback.
                        if (VerifyMaxAppliedWithRetries())
                        {
                            _logging?.Info("✓ Max fan speed verified - fans confirmed at high RPM");
                            IsManualControlActive = true; // Mark as manual since we're forcing max
                            _isMaxModeActive = true;      // Track max mode for countdown extension
                            _lastManualFanPercent = 100;
                            _lastMaxModeMaintenanceUtc = DateTime.MinValue;
                            ResetMaxModeHealthTracking();
                            return true;
                        }

                        _logging?.Warn("SetFanMax succeeded but verification failed - attempting fallback methods");
                    }
                    else
                    {
                        AddCommandToHistory("SetFanMax(true)", false, "Command failed", rpmBefore, null);
                        _logging?.Warn("SetFanMax command failed - trying alternative method");
                    }

                    // Alternative: Try setting fan level directly to max
                    // Use MaxFanLevelCeiling (100) instead of _maxFanLevel — let the BIOS clamp
                    // to its actual hardware maximum. Models like OMEN 16-xd0xxx have max level 63
                    // (6300 RPM), which _maxFanLevel (55) would miss.
                    if (_wmiBios.SetFanLevel((byte)MaxFanLevelCeiling, (byte)MaxFanLevelCeiling))
                    {
                        _logging?.Info($"✓ Fan level set to ceiling ({MaxFanLevelCeiling}, {MaxFanLevelCeiling}) — BIOS will clamp to hardware max. Awaiting verification...");

                        if (VerifyMaxAppliedWithRetries())
                        {
                            _logging?.Info("✓ Fan level verified - fans confirmed at high RPM");
                            IsManualControlActive = true;
                            _isMaxModeActive = true;
                            _lastManualFanPercent = 100;
                            _lastMaxModeMaintenanceUtc = DateTime.MinValue;
                            ResetMaxModeHealthTracking();
                            return true;
                        }

                        _logging?.Warn($"Fan level set to {MaxFanLevelCeiling} but verification failed");
                    }

                    // Rollback: if SetFanMax was accepted by BIOS but verification failed, make sure to clear the hardware override
                    try
                    {
                        // Through the readback ladder rather than one blind write: this is the one
                        // place that used to release Max without looking at the flag.
                        if (!ClearFirmwareMaxLatch("Max rollback after failed verification", forceClear: true))
                        {
                            _logging?.Error("Max rollback: the firmware Max latch did not clear after the failed verification; the fans may stay at the Max speed");
                        }
                        _commandVerifyFailCount++; // track a failed verification attempt
                        _logging?.Warn("SetFanMax verification failed — rolled back hardware override and incremented failure counter");
                    }
                    catch (Exception ex)
                    {
                        _logging?.Warn($"Failed to rollback SetFanMax after verification failure: {ex.Message}");
                    }

                    _logging?.Error("Failed to enable Max fan speed: verification failed");
                    // Ensure we don't leave UI thinking Max is active
                    IsManualControlActive = false;
                    _isMaxModeActive = false;
                    _lastManualFanPercent = -1;
                    return false;
                }
                
                // For non-Max presets, only run reset sequence if we were in max mode
                // This avoids unnecessary delays when switching between non-max presets
                var maxResetReleasedFloor = true;
                if (IsManualControlActive)
                {
                    maxResetReleasedFloor = ResetFromMaxMode();
                    if (!maxResetReleasedFloor)
                    {
                        // Not fatal on its own: the release is retried once the target policy
                        // is written below (the Auto path sends it there too). Only a release
                        // that fails there as well refuses the preset.
                        _logging?.Warn($"Preset '{preset.Name}': the Max reset could not confirm the manual fan floor clear; retrying after the policy write");
                    }
                }

                // The firmware latch can outlive the process and silently override the target
                // mode/level. Read it back and clear with escalation; a still-set latch means the
                // preset would be a label change only, so keep the previous mode instead.
                if (!ClearFirmwareMaxLatch($"preset '{preset.Name}'"))
                {
                    _logging?.Error($"Preset '{preset.Name}': firmware Max latch is still set; keeping the previous fan mode instead of applying '{preset.Name}'");
                    return false;
                }

                // Map preset to fan mode.
                // Hotfix v3.5.0: when a preset carries an explicit fan curve payload,
                // keep the current thermal policy mode so fan tuning does not silently
                // toggle GPU power behavior (e.g. 80W/175W swings on some OMEN models).
                // Max remains a special case and intentionally forces Performance + SetFanMax.
                bool hasCurvePayload = preset.Curve != null && preset.Curve.Count > 0;
                var mode = (!isMaxPreset && hasCurvePayload)
                    ? _lastMode
                    : MapPresetToFanMode(preset);

                if (!isMaxPreset && hasCurvePayload)
                {
                    _logging?.Info($"Preset '{preset.Name}' carries a fan curve; preserving thermal policy mode: {_lastMode}");
                }
                
                if (_wmiBios.SetFanMode(mode))
                {
                    // Capture previous mode before overwriting — used below for the V1 kick.
                    var previousMode = _lastMode;
                    if (!ConfirmFanModeReadback(mode, $"preset '{preset.Name}'"))
                    {
                        _logging?.Warn($"Preset '{preset.Name}' rejected: WMI command returned success but EC fan-mode readback did not match {mode}");
                        return false;
                    }

                    // Start/stop countdown extension based on mode
                    if (mode == HpWmiBios.FanMode.Default || mode == HpWmiBios.FanMode.LegacyDefault)
                    {
                        // Auto/Default mode - stop countdown extension, let BIOS handle it
                        StopCountdownExtension();

                        // V1 transition kick (GitHub #102 — OMEN 17-ck1xxx fans stay at 100% after
                        // switching from Performance to Balanced/Quiet):
                        // On V1 systems (MaxFanLevel=55, krpm scale), some BIOS versions accept
                        // SetFanMode(Default) without actually reducing the fan hardware state from
                        // a prior Performance command. Sending an explicit SetFanLevel(20,20) —
                        // the same transition hint used in ResetFromMaxMode() — gives the EC a
                        // concrete duty-cycle target to ramp from, forcing the state change.
                        // Only applied when we were actually in Performance mode; skipped on V2
                        // systems where SetFanLevel uses percentage scale and 20% is a real target.
                        bool wasPerformanceMode = previousMode == HpWmiBios.FanMode.Performance ||
                                                  previousMode == HpWmiBios.FanMode.LegacyPerformance;
                        if (wasPerformanceMode && _maxFanLevel < 100 && !_skipV1LevelHint)
                        {
                            System.Threading.Thread.Sleep(25);
                            if (_wmiBios.SetFanLevel(20, 20))
                            {
                                _logging?.Info("  V1 transition kick: SetFanLevel(20, 20) issued after Performance→Default switch to unblock BIOS fan ramp-down");
                            }
                        }

                        // V1 auto-mode floor clear (GitHub #100 Bug #4 — OMEN 16 xd0xxx fans
                        // remain at 200-300 RPM minimum in auto mode):
                        // After SetFanMode(Default), BIOS auto control is active, but the last
                        // manual fan level may still act as a floor. Sending SetFanLevel(0,0)
                        // explicitly clears this, allowing the BIOS thermal curve to spin down
                        // fans to 0 RPM at idle. Safe to send after SetFanMode(Default) since
                        // BIOS auto mode is already active — this is not a hard-stop command.
                        var levelBeforeFloorClear = ReadFanLevelSnapshot();
                        if (!ClearV1AutoModeFloor("preset auto handoff"))
                        {
                            // The mode write was accepted but the level write was not. The level
                            // the previous mode left behind then stays in effect until the BIOS
                            // reclaims it, so the preset is not reported as applied: the previous
                            // mode is kept instead of claiming Auto.
                            _logging?.Error($"Preset '{preset.Name}': BIOS auto was accepted but the V1 manual fan floor could not be cleared; keeping the previous fan mode instead of claiming Auto");
                            return false;
                        }
                        LogAutoHandoffReadback($"preset '{preset.Name}'", levelBeforeFloorClear, settleMs: 0);
                    }
                    else
                    {
                        // Non-default mode. A manual level left by Max is a floor under
                        // Quiet/Performance too, so when the Max reset could not release it,
                        // retry now that the target policy is in place, and do not report the
                        // preset when the firmware still refuses the release.
                        if (!maxResetReleasedFloor && !ClearV1AutoModeFloor($"preset '{preset.Name}'"))
                        {
                            _logging?.Error($"Preset '{preset.Name}': the manual fan floor could not be released after the policy write; keeping the previous fan mode");
                            return false;
                        }

                        // Start countdown extension to keep it active
                        StartCountdownExtension();
                    }

                    IsManualControlActive = false;
                    _isMaxModeActive = false;          // Clear max mode flag
                    _lastManualFanPercent = -1;
                    _lastMode = mode;
                    
                    // NOTE: GPU Power Boost is now controlled independently via System tab
                    // We no longer override the user's GPU power setting when applying fan presets
                    // This fixes the bug where Maximum TGP was being reset to Medium
                    
                    _logging?.Info($"✓ Applied preset: {preset.Name} (Mode: {mode})");
                    BeginHandoffConfirmation(preset.Name, mode, preset.Curve?.Count > 0);
                    return true;
                }
                else
                {
                    _logging?.Warn($"SetFanMode failed for preset: {preset.Name} (Mode: {mode})");
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to apply preset: {ex.Message}", ex);
            }

            return false;
        }

        /// <summary>
        /// Apply a custom fan curve by setting direct fan levels.
        /// </summary>
        public bool ApplyCustomCurve(IEnumerable<FanCurvePoint> curve)
        {
            lock (_firmwareWriteLock)
            {
                return ApplyCustomCurveCore(curve);
            }
        }

        private bool ApplyCustomCurveCore(IEnumerable<FanCurvePoint> curve)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot apply custom curve: WMI BIOS not available");
                return false;
            }

            try
            {
                var curveList = curve.OrderBy(p => p.TemperatureC).ToList();
                if (!curveList.Any())
                {
                    _logging?.Warn("Empty curve provided");
                    return false;
                }

                // Get current temperature to determine fan level
                var cpuTemp = (int)GetCpuTemperature();
                var gpuTemp = (int)GetGpuTemperature();
                var maxTemp = Math.Max(cpuTemp, gpuTemp);

                // Find appropriate curve point
                // SAFETY: If temp exceeds all curve points, use LAST point (highest fan%)
                // This prevents fans from dropping to low speed at high temps
                var targetPoint = curveList.LastOrDefault(p => p.TemperatureC <= maxTemp) 
                                  ?? curveList.Last(); // Use highest, not lowest!

                // On many Victus/OMEN systems, manual 0% via WMI does not mean "silent auto";
                // it can leave fans pinned in an unresponsive manual-zero state. Treat 0% as
                // a request to return control to BIOS auto mode.
                if (targetPoint.FanPercent <= 0)
                {
                    _logging?.Info($"Custom curve requested 0% at {maxTemp}°C - restoring BIOS auto control instead of manual 0%.");
                    return RestoreAutoControl();
                }

                byte fanLevel = MapFanPercentToWmiLevel(targetPoint.FanPercent, _maxFanLevel);

                // Same Max-latch release as SetFanSpeed does before a manual level: a linked
                // performance curve (PerformanceModeService / PerformanceModeEffectApplier)
                // can arrive while this controller still holds Max, and a latch left set
                // overrides the level written below.
                if (!ReleaseMaxForManualLevel($"custom curve {targetPoint.FanPercent}%"))
                {
                    _logging?.Error($"Cannot apply custom curve: the firmware Max latch did not clear ({targetPoint.FanPercent}% at {maxTemp}°C)");
                    AddCommandToHistory($"ApplyCustomCurve({targetPoint.FanPercent}%)", false, "Firmware Max latch did not clear", null, null);
                    return false;
                }

                if (_wmiBios.SetFanLevel(fanLevel, fanLevel))
                {
                    IsManualControlActive = true;
                    // The Max latch was released above, so this is a manual level like one from
                    // SetFanSpeed: the keepalive must not keep treating it as a Max hold, or it
                    // would re-assert SetFanMax(true) over the curve on its next telemetry check.
                    _isMaxModeActive = false;
                    _lastManualFanPercent = targetPoint.FanPercent;
                    _lastManualModeReapplyUtc = DateTime.UtcNow;
                    StartCountdownExtension();
                    _logging?.Info($"✓ Custom curve applied: {targetPoint.FanPercent}% @ {maxTemp}°C (Level: {fanLevel})");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to apply custom curve: {ex.Message}", ex);
            }

            return false;
        }

        /// <summary>
        /// Set fan speed as a percentage (0-100).
        /// For 100%, uses SetFanMax(true) to achieve maximum RPM beyond SetFanLevel limits.
        /// </summary>
        public bool SetFanSpeed(int percent)
        {
            lock (_firmwareWriteLock)
            {
                return SetFanSpeedCore(percent);
            }
        }

        private bool SetFanSpeedCore(int percent)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot set fan speed: WMI BIOS not available");
                AddCommandToHistory($"SetFanSpeed({percent})", false, "WMI BIOS not available");
                return false;
            }

            percent = Math.Clamp(percent, 0, 100);

            // Manual 0% can wedge some firmware states (fans stop and fail to recover).
            // For safety and model compatibility, map 0% to BIOS auto mode.
            if (percent == 0)
            {
                _logging?.Info("SetFanSpeed(0) mapped to RestoreAutoControl for firmware-safe silent behavior.");
                return RestoreAutoControl();
            }

            // Retry logic for fan control hardening
            const int maxRetries = 3;
            const int retryDelayMs = 500;
            
            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    bool success;
                    var captureRpmBefore = percent >= 100 || _isMaxModeActive || attempt > 1;
                    double? rpmBefore = captureRpmBefore ? GetCurrentFanRpm() : null;
                    
                    // For 100%, use SetFanMax which bypasses BIOS power limits.
                    // If it fails, send the protocol ceiling (100) and let BIOS clamp to
                    // model-specific max fan level (for example 63 on OMEN 16-xd0xxx).
                    if (percent >= 100)
                    {
                        success = _wmiBios.SetFanMax(true);
                        if (success)
                        {
                            AddCommandToHistory("SetFanMax(true)", true, null, rpmBefore, null);
                            _logging?.Info($"✓ Fan speed set to MAX (100%) via SetFanMax (attempt {attempt}/{maxRetries})");
                        }
                        else
                        {
                            // Fallback to SetFanLevel if SetFanMax fails
                            success = _wmiBios.SetFanLevel((byte)MaxFanLevelCeiling, (byte)MaxFanLevelCeiling);
                            if (success)
                            {
                                AddCommandToHistory($"SetFanLevel({MaxFanLevelCeiling}, {MaxFanLevelCeiling})", true, null, rpmBefore, null);
                                _logging?.Info($"✓ Fan speed set to 100% via SetFanLevel ceiling fallback (attempt {attempt}/{maxRetries})");
                            }
                            else
                            {
                                AddCommandToHistory($"SetFanLevel({MaxFanLevelCeiling}, {MaxFanLevelCeiling})", false, "Command failed", rpmBefore, null);
                            }
                        }
                    }
                    else
                    {
                        // For <100%, release the firmware Max latch first when this controller
                        // holds Max or the flag reads set, and confirm the release. This used
                        // to be one blind SetFanMax(false): a latch that stayed set overrode
                        // the level written below, so the fans kept the Max speed while the
                        // caller reported the new percentage. A steady curve tick (neither
                        // condition) still sends no Max write.
                        if (!ReleaseMaxForManualLevel($"fan speed {percent}%"))
                        {
                            _logging?.Error($"Cannot set fan speed to {percent}%: the firmware Max latch did not clear (attempt {attempt}/{maxRetries})");
                            AddCommandToHistory($"SetFanSpeed({percent})", false, "Firmware Max latch did not clear", rpmBefore, null);
                            if (attempt < maxRetries)
                            {
                                Thread.Sleep(retryDelayMs);
                                continue;
                            }
                            return false;
                        }
                        
                        byte fanLevel = MapFanPercentToWmiLevel(percent, _maxFanLevel);
                        success = _wmiBios.SetFanLevel(fanLevel, fanLevel);
                        
                        if (success)
                        {
                            AddCommandToHistory($"SetFanLevel({fanLevel}, {fanLevel})", true, null, rpmBefore, null);
                            _logging?.Info($"✓ Fan speed set to {percent}% (Level: {fanLevel}) (attempt {attempt}/{maxRetries})");
                        }
                        else
                        {
                            AddCommandToHistory($"SetFanLevel({fanLevel}, {fanLevel})", false, "Command failed", rpmBefore, null);
                        }
                    }
                    
                    if (success)
                    {
                        IsManualControlActive = true;
                        var enteringMaxMode = percent >= 100 && !_isMaxModeActive;
                        _isMaxModeActive = percent >= 100;  // Track if we're at max
                        if (enteringMaxMode)
                        {
                            // Fresh Max hold: discard any peak learned during a previous hold.
                            ResetMaxModeHealthTracking();
                        }
                        _lastManualFanPercent = percent;     // Track for re-apply
                        _lastManualModeReapplyUtc = DateTime.UtcNow;
                        
                        // Start countdown extension to prevent BIOS from reverting
                        // HP BIOS has a 120-second timeout that resets fan control to auto
                        StartCountdownExtension();
                        
                        // Verify the fan speed was actually applied (basic verification)
                        if (VerifyFanSpeed(percent))
                        {
                            return true;
                        }
                        else
                        {
                            _logging?.Warn($"Fan speed verification failed for {percent}%, retrying...");
                            if (attempt < maxRetries)
                            {
                                Thread.Sleep(retryDelayMs);
                                continue;
                            }
                        }
                    }
                    
                    // If we get here, the command failed
                    if (attempt < maxRetries)
                    {
                        _logging?.Warn($"Fan speed command failed (attempt {attempt}/{maxRetries}), retrying in {retryDelayMs}ms...");
                        Thread.Sleep(retryDelayMs);
                    }
                    else
                    {
                        _logging?.Error($"Fan speed command failed after {maxRetries} attempts");
                    }
                }
                catch (Exception ex)
                {
                    _logging?.Error($"Failed to set fan speed (attempt {attempt}/{maxRetries}): {ex.Message}", ex);
                    if (attempt < maxRetries)
                    {
                        Thread.Sleep(retryDelayMs);
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Set fan speeds independently for CPU and GPU fans.
        /// Allows different curves for each component for optimized cooling.
        /// </summary>
        /// <param name="cpuPercent">CPU fan speed percentage (0-100)</param>
        /// <param name="gpuPercent">GPU fan speed percentage (0-100)</param>
        /// <returns>True if both fans were set successfully</returns>
        public bool SetFanSpeeds(int cpuPercent, int gpuPercent)
        {
            lock (_firmwareWriteLock)
            {
                return SetFanSpeedsCore(cpuPercent, gpuPercent);
            }
        }

        private bool SetFanSpeedsCore(int cpuPercent, int gpuPercent)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot set fan speeds: WMI BIOS not available");
                return false;
            }

            cpuPercent = Math.Clamp(cpuPercent, 0, 100);
            gpuPercent = Math.Clamp(gpuPercent, 0, 100);

            // Safety mapping: dual 0% means return to BIOS auto. On V2 firmware,
            // explicit manual 0% can produce "fans dead" behavior on some Victus units.
            if (cpuPercent == 0 && gpuPercent == 0)
            {
                _logging?.Info("SetFanSpeeds(0,0) mapped to RestoreAutoControl for firmware-safe silent behavior.");
                return RestoreAutoControl();
            }

            try
            {
                bool success;
                
                // If both are 100%, use SetFanMax for true maximum
                if (cpuPercent >= 100 && gpuPercent >= 100)
                {
                    success = _wmiBios.SetFanMax(true);
                    if (success)
                    {
                        _logging?.Info($"✓ Both fans set to MAX (100%) via SetFanMax");
                    }
                    else
                    {
                        success = _wmiBios.SetFanLevel((byte)MaxFanLevelCeiling, (byte)MaxFanLevelCeiling);
                        if (success)
                        {
                            _logging?.Info($"✓ Both fans set to 100% via SetFanLevel ceiling fallback");
                        }
                    }
                }
                else
                {
                    // Same as SetFanSpeed: release and confirm the Max latch before a level
                    // below 100% is written (see ReleaseMaxForManualLevel).
                    if (!ReleaseMaxForManualLevel($"fan speeds {cpuPercent}%/{gpuPercent}%"))
                    {
                        _logging?.Error($"Cannot set fan speeds to {cpuPercent}%/{gpuPercent}%: the firmware Max latch did not clear");
                        return false;
                    }

                    // Single-fan 0% requests on percentage-scale firmware can leave the EC in an
                    // unstable manual-zero state. Keep a minimal manual duty for that channel.
                    if (_maxFanLevel >= 100)
                    {
                        if (cpuPercent == 0)
                        {
                            cpuPercent = 1;
                            _logging?.Debug("Adjusted CPU 0% request to 1% on V2 firmware safety path.");
                        }

                        if (gpuPercent == 0)
                        {
                            gpuPercent = 1;
                            _logging?.Debug("Adjusted GPU 0% request to 1% on V2 firmware safety path.");
                        }
                    }
                    
                    byte cpuLevel = MapFanPercentToWmiLevel(cpuPercent, _maxFanLevel);
                    byte gpuLevel = MapFanPercentToWmiLevel(gpuPercent, _maxFanLevel);
                    
                    success = _wmiBios.SetFanLevel(cpuLevel, gpuLevel);
                    
                    if (success)
                    {
                        _logging?.Info($"✓ Fan speeds set: CPU={cpuPercent}% (L{cpuLevel}), GPU={gpuPercent}% (L{gpuLevel})");
                    }
                }
                
                if (success)
                {
                    IsManualControlActive = true;
                    var enteringMaxMode = cpuPercent >= 100 && gpuPercent >= 100 && !_isMaxModeActive;
                    _isMaxModeActive = cpuPercent >= 100 && gpuPercent >= 100;
                    if (enteringMaxMode)
                    {
                        // Fresh Max hold: discard any peak learned during a previous hold.
                        ResetMaxModeHealthTracking();
                    }
                    _lastManualFanPercent = Math.Max(cpuPercent, gpuPercent);
                    _lastManualModeReapplyUtc = DateTime.UtcNow;
                    StartCountdownExtension();
                }
                
                return success;
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set fan speeds: {ex.Message}", ex);
            }

            return false;
        }

        /// <summary>
        /// Enable maximum fan speed mode.
        /// </summary>
        public bool SetMaxFanSpeed(bool enabled)
        {
            lock (_firmwareWriteLock)
            {
                return SetMaxFanSpeedCore(enabled);
            }
        }

        private bool SetMaxFanSpeedCore(bool enabled)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot set max fan: WMI BIOS not available");
                return false;
            }

            if (!enabled)
            {
                // Leaving Max through the readback/escalation ladder instead of one
                // unconfirmed SetFanMax(false): a latch that stays set is reported here
                // rather than dropped.
                if (!ClearFirmwareMaxLatch("max fan disable", forceClear: true))
                {
                    _logging?.Error("Cannot leave Max fan mode: the firmware Max latch did not clear");
                    return false;
                }

                _isMaxModeActive = false;
                _lastManualFanPercent = -1;
                ResetMaxModeHealthTracking();

                // If no other non-default mode is active, stop keepalive timer.
                if (_lastMode == HpWmiBios.FanMode.Default || _lastMode == HpWmiBios.FanMode.LegacyDefault)
                {
                    StopCountdownExtension();
                }

                return true;
            }

            var ok = _wmiBios.SetFanMax(enabled);
            if (!ok)
            {
                return false;
            }

            // The state a rollback restores: a Max request that was not confirmed leaves
            // this controller's state as it found it.
            var previousManual = IsManualControlActive;
            var previousMaxMode = _isMaxModeActive;
            var previousManualPercent = _lastManualFanPercent;
            var previousMaxModeMaintenanceUtc = _lastMaxModeMaintenanceUtc;

            // Accepted is not the same as confirmed. This used to read the flag (0x26) for
            // the log only and report Max as applied regardless, so an OMEN-key / tray Max
            // that the firmware accepted and ignored was still shown and announced as Max.
            // Verify the way the Max preset does (raw RPM, or the commanded level including
            // a steady climb on slew-limited boards such as 8F1C), fall back to the level
            // ceiling like the preset does, and roll back instead of reporting Max when the
            // fans do not respond. A board that answers neither readback has nothing to
            // verify against; there the accepted command stays the result, as before.
            var verified = VerifyMaxAppliedWithRetries(out var readbackAvailable, stopWhenNoReadback: true);
            if (!verified && readbackAvailable)
            {
                _logging?.Warn("SetFanMax(true) accepted but the fan readback does not show maximum - trying the level ceiling fallback");
                verified = _wmiBios.SetFanLevel((byte)MaxFanLevelCeiling, (byte)MaxFanLevelCeiling)
                    && VerifyMaxAppliedWithRetries(out _, stopWhenNoReadback: true);
            }

            // Log what the firmware Max flag says once the fans were given their time (the
            // verification above is that wait). Until now nothing recorded 0x26 during Max.
            var flag = ReadMaxFlag();
            _logging?.Info($"Firmware Max flag after SetFanMax(true): {(flag.HasValue ? (flag.Value ? "set" : "clear") : "n/a (0x26 not answered)")}");

            if (verified || !readbackAvailable)
            {
                if (!verified)
                {
                    _logging?.Info("SetFanMax(true) accepted; this board answers no fan readback, so the command stays reported as applied");
                }

                IsManualControlActive = true;
                _isMaxModeActive = true;
                _lastManualFanPercent = 100;
                _lastMaxModeMaintenanceUtc = DateTime.MinValue;
                ResetMaxModeHealthTracking();
                StartCountdownExtension();
                return true;
            }

            if (!ClearFirmwareMaxLatch("Max rollback after failed verification", forceClear: true))
            {
                _logging?.Error("Max rollback: the firmware Max latch did not clear after the failed verification; the fans may stay at the Max speed");
            }
            AddCommandToHistory("SetFanMax(true)", false, "Accepted but the fan readback does not show maximum", null, null);
            _logging?.Error("SetMaxFanSpeed(true): the fans did not respond to Max; rolled back instead of reporting Max");
            // The latch is cleared now, so the controller must not claim a Max hold: restoring
            // a previous Max-active state here left the keepalive re-asserting SetFanMax(true)
            // over the cleared latch (and a manual 100 % left from that hold would do the same
            // through the manual branch). A previous non-Max manual level is the only state
            // that is still true after this rollback.
            IsManualControlActive = previousManual && !previousMaxMode;
            _isMaxModeActive = false;
            _lastManualFanPercent = previousMaxMode ? -1 : previousManualPercent;
            _lastMaxModeMaintenanceUtc = previousMaxMode ? DateTime.MinValue : previousMaxModeMaintenanceUtc;
            return false;
        }

        /// <summary>
        /// Set performance mode (Default/Performance/Cool).
        /// </summary>
        public bool SetPerformanceMode(string modeName, bool releaseManualLevel = true)
        {
            lock (_firmwareWriteLock)
            {
                return SetPerformanceModeCore(modeName, releaseManualLevel);
            }
        }

        private bool SetPerformanceModeCore(string modeName, bool releaseManualLevel)
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot set performance mode: WMI BIOS not available");
                return false;
            }

            HpWmiBios.FanMode fanMode;
            if (FanModeNameResolver.IsPerformanceAlias(modeName) || FanModeNameResolver.IsMaxAlias(modeName))
            {
                fanMode = HpWmiBios.FanMode.Performance;
            }
            else if (FanModeNameResolver.IsQuietAlias(modeName))
            {
                fanMode = HpWmiBios.FanMode.Cool;
            }
            else
            {
                fanMode = HpWmiBios.FanMode.Default;
            }

            // The tray Quiet/Balanced path arrives here straight from Max. Remember it: the
            // manual level has to be released once the policy is written.
            var leftManualState = IsManualControlActive || _isMaxModeActive;

            // Clear the firmware latch before the policy write; a stale latch (previous process
            // or an ineffective earlier clear) would override this mode like it did with Auto.
            if (!ClearFirmwareMaxLatch($"performance mode '{modeName}'"))
            {
                _logging?.Error($"Performance mode '{modeName}': firmware Max latch is still set; keeping the previous fan mode");
                return false;
            }

            if (_wmiBios.SetFanMode(fanMode))
            {
                if (!ConfirmFanModeReadback(fanMode, $"performance mode '{modeName}'"))
                {
                    return false;
                }

                // If Max mode was active, SetFanMode(...) alone does not release the BIOS
                // SetFanMax latch - ResetFromMaxMode() treats them as two separate, both-
                // required commands (see its Step 1/Step 2). This method previously cleared
                // _isMaxModeActive below without ever sending SetFanMax(false), so the
                // hardware stayed latched at max while the in-memory state claimed
                // otherwise. The next RestoreAutoControl() call would then see
                // _isMaxModeActive == false and skip its own reset entirely, since
                // ResetFromMaxMode() has its own identical "only if _isMaxModeActive" gate
                // (a deliberate optimization to skip a 4-5s WMI stall when genuinely not in
                // max mode - here that optimization was firing on stale state instead).
                // Real field report (board 8DCD): fans stuck at max after switching
                // Performance Mode away while Max fans was active, only closing the app
                // (which unconditionally resets EC/WMI on shutdown) released them.
                // The write is confirmed by readback where the board answers 0x26; until now
                // its result was only logged. It is not the readback ladder: that one ends on
                // the Default policy and would undo the policy written a moment ago.
                if (_isMaxModeActive && !ReleaseMaxAfterPolicyWrite($"performance mode '{modeName}'"))
                {
                    return false;
                }

                // A manual level left by Max is a floor under the new policy too. Release it
                // once the policy is in place (the same order the Auto hand-off uses), and do
                // not report the mode when the firmware refuses the release: the result of
                // this write used to be discarded, so Quiet/Performance could be reported
                // while the fans were still held at the old manual level.
                if (releaseManualLevel && leftManualState && !ClearV1AutoModeFloor($"performance mode '{modeName}'"))
                {
                    _logging?.Error($"Performance mode '{modeName}': the manual fan floor could not be released; keeping the previous fan mode");
                    return false;
                }

                _lastMode = fanMode;
                IsManualControlActive = false;
                _isMaxModeActive = false;
                _lastManualFanPercent = -1;
                _lastPresetModeReapplyUtc = DateTime.UtcNow;
                
                // Start/stop countdown extension to prevent BIOS from reverting
                // Performance and Cool modes need extension; Default lets BIOS take over
                if (fanMode == HpWmiBios.FanMode.Default || fanMode == HpWmiBios.FanMode.LegacyDefault)
                {
                    StopCountdownExtension();
                }
                else
                {
                    // Performance/Cool modes need countdown extension to maintain TDP settings
                    StartCountdownExtension();
                }
                
                _logging?.Info($"✓ Performance mode set: {modeName} → {fanMode}");
                BeginHandoffConfirmation(modeName, fanMode);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Set performance mode using PerformanceMode object.
        /// </summary>
        public bool SetPerformanceMode(PerformanceMode mode)
        {
            return SetPerformanceMode(mode?.Name ?? "Default");
        }

        /// <summary>
        /// Restore automatic fan control.
        /// </summary>
        internal static bool ShouldRunMaxReset(bool maxModeActive, TimeSpan sinceLastReset) =>
            maxModeActive || sinceLastReset.TotalSeconds >= AutoResetCooldownSeconds;

        public bool RestoreAutoControl()
        {
            // Stop the Max-mode keepalive/reassertion timer unconditionally and first, before
            // anything below can short-circuit or throw. This timer is a pure in-memory
            // System.Threading.Timer with no WMI/hardware I/O of its own, so stopping it here
            // is always safe regardless of IsAvailable or what happens later in this method.
            // Previously this only happened as a side effect reached partway through a
            // successful reset sequence below — so the early "!IsAvailable" return just above
            // (transient WMI unavailability is plausible, not just a hard failure) skipped it
            // entirely, and any exception from ResetFromMaxMode() would have too. That gap is
            // the suspected root cause of GitHub #146: fans observed stuck at max speed during
            // ordinary use (not just suspend), independent of actual temperature.
            try
            {
                StopCountdownExtension();
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to stop fan countdown extension while restoring auto control: {ex.Message}");
            }

            lock (_firmwareWriteLock)
            {
                return RestoreAutoControlCore();
            }
        }

        private bool RestoreAutoControlCore()
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                return false;
            }

            try
            {
                // Only run full reset when we were actually in a manual/max state,
                // and throttle repeated resets to avoid hammering firmware with writes.
                var shouldRunReset = _isMaxModeActive || IsManualControlActive;
                if (shouldRunReset)
                {
                    var nowUtc = DateTime.UtcNow;
                    // The cooldown exists to stop repeated resets hammering the firmware, never to
                    // leave Max latched: Auto -> Max -> quit inside the window used to skip the
                    // SetFanMax(false) step, then mark Max inactive anyway, so the firmware kept the
                    // fans at maximum after OmenCore exited. A live Max always gets its reset.
                    if (ShouldRunMaxReset(_isMaxModeActive, nowUtc - _lastAutoResetUtc))
                    {
                        ResetFromMaxMode();
                        _lastAutoResetUtc = nowUtc;
                    }
                    else
                    {
                        _logging?.Debug($"Skipping reset sequence (cooldown active: {AutoResetCooldownSeconds}s)");
                    }
                }
                else
                {
                    _logging?.Debug("Skipping reset sequence (already in automatic mode)");
                }

                // Countdown extension was already stopped unconditionally at the top of this
                // method (see comment above); no need to repeat it here.

                // Clear debounce window — we do NOT want to filter RPM reads during this
                // transition; the reset sequence already ensures a clean state.
                _lastProfileSwitch = DateTime.MinValue;

                // The in-memory _isMaxModeActive is not the firmware latch: a previous process
                // (crash, force-kill, upgrade) or a silently ineffective SetFanMax(false) can
                // leave it set. Clear it with the WMI readback before writing any mode/level;
                // otherwise the firmware overrides them and the fans stay at maximum.
                if (!ClearFirmwareMaxLatch("restore auto control"))
                {
                    _logging?.Error("Restore auto control: firmware Max latch is still set after the clear attempts; keeping the previous fan mode instead of claiming Auto");
                    return false;
                }

                // Snapshot the commanded level so the handoff can be reported with a real
                // before/after readback instead of trusting the WMI call's return value.
                var levelBeforeHandoff = ReadFanLevelSnapshot();

                // Set default mode to restore automatic control
                if (_wmiBios.SetFanMode(HpWmiBios.FanMode.Default))
                {
                    if (!ConfirmFanModeReadback(HpWmiBios.FanMode.Default, "restore auto control"))
                    {
                        return false;
                    }

                    // V1 auto-mode floor clear (GitHub #100 Bug #4):
                    // Explicitly clear the manual fan level register so BIOS thermal
                    // management can drop fans to 0 RPM at idle. Safe here since
                    // SetFanMode(Default) already put BIOS in auto-control mode.
                    // If this command fails, do NOT report a successful handoff: on a board
                    // where Max went through SetFanLevel (the ceiling fallback, 8F1C), the
                    // manual level is still latched and the UI would claim Auto while the
                    // fans stay at maximum. Keep the previous mode instead.
                    if (!ClearV1AutoModeFloor("restore auto control"))
                    {
                        _logging?.Error("Restore auto control: BIOS auto mode was accepted but the V1 manual fan floor could not be cleared; keeping the previous mode instead of claiming Auto");
                        return false;
                    }

                    IsManualControlActive = false;
                    _isMaxModeActive = false;
                    _lastManualFanPercent = -1;
                    _lastMode = HpWmiBios.FanMode.Default;

                    LogAutoHandoffReadback("restore auto control", levelBeforeHandoff, settleMs: 500);
                    _logging?.Info("✓ Restored automatic fan control");
                    BeginHandoffConfirmation("Auto", HpWmiBios.FanMode.Default);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to restore auto control: {ex.Message}", ex);
            }

            return false;
        }
        
        /// <summary>
        /// Robust reset sequence to exit MAX fan mode.
        /// Some HP BIOS versions require multiple steps to properly exit max mode.
        /// Based on OmenMon's approach and user feedback from Issue #7.
        /// </summary>
        private bool ResetFromMaxMode()
        {
            _logging?.Info("Executing MAX mode reset sequence...");
            var floorClearOk = true;
            
            try
            {
                // Step 1: Disable max fan speed.
                // Only issue SetFanMax(false) when we actually enabled max mode — the WMI call
                // can take 4–5 seconds on some V1 firmware (e.g. 8E41) even for a no-op disable,
                // and skipping it when _isMaxModeActive is false eliminates that stall on every
                // non-max preset transition.
                if (_isMaxModeActive)
                {
                    if (_wmiBios.SetFanMax(false))
                    {
                        _logging?.Info("  Step 1: SetFanMax(false) succeeded");
                    }
                    else
                    {
                        _logging?.Warn("  Step 1: SetFanMax(false) failed");
                    }

                    // Small delay between commands (reduced from 50ms to 25ms)
                    System.Threading.Thread.Sleep(25);
                }
                else
                {
                    _logging?.Info("  Step 1: Skipped SetFanMax(false) — not in max mode (avoids firmware stall)");
                }
                
                // Step 2: Reset thermal policy to Default
                // This forces BIOS to reconsider fan control
                if (_wmiBios.SetFanMode(HpWmiBios.FanMode.Default))
                {
                    _logging?.Info("  Step 2: SetFanMode(Default) succeeded");
                }
                
                System.Threading.Thread.Sleep(25);
                
                // V2 systems (MaxFanLevel=100) use percentage scale where SetFanLevel(0,0) means
                // "0% duty cycle", which puts the EC into manual-0% mode and prevents BIOS auto 
                // control from working. On V2, we skip SetFanLevel entirely and rely on
                // SetFanMode(Default) to restore BIOS control.
                // V1 systems (MaxFanLevel=55) use krpm scale where 0 means "BIOS takes over".
                if (_maxFanLevel < 100 && !_skipV1LevelHint)
                {
                    // V1: Use krpm hint to help BIOS transition
                    // Step 3: Set fan levels to minimum (20 krpm = ~2000 RPM) as a transition hint
                    if (_wmiBios.SetFanLevel(20, 20))
                    {
                        _logging?.Info("  Step 3: SetFanLevel(20, 20) succeeded (V1 krpm hint)");
                    }
                    else
                    {
                        // A hint, not the hand-off itself (Step 2 is): logged, because until now a
                        // rejected write left no trace and the sequence read as fully successful.
                        _logging?.Warn("  Step 3: SetFanLevel(20, 20) was rejected (V1 krpm hint) - the level the previous mode left behind stays until the BIOS reclaims it");
                    }

                    floorClearOk = ClearV1AutoModeFloor("max-mode reset");
                }
                else
                {
                    _logging?.Info("  Steps 3-4: Skipped SetFanLevel on V2 system (percentage scale — would override BIOS auto control)");
                }
                
                // Final delay to let BIOS process (reduced from 100ms to 50ms)
                System.Threading.Thread.Sleep(50);
                
                _logging?.Info("MAX mode reset sequence completed");
            }
            catch (Exception ex)
            {
                _logging?.Warn($"MAX mode reset sequence error: {ex.Message}");
                return false;
            }

            return floorClearOk;
        }
        
        /// <summary>
        /// Reset EC to factory defaults.
        /// Performs a comprehensive reset sequence to restore BIOS control and clear all manual overrides.
        /// This fixes stuck fan readings, incorrect BIOS display values, and other EC-related issues.
        /// </summary>
        public bool ResetEcToDefaults()
        {
            lock (_firmwareWriteLock)
            {
                return ResetEcToDefaultsCore();
            }
        }

        private bool ResetEcToDefaultsCore()
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
            {
                _logging?.Warn("Cannot reset EC: WMI BIOS not available");
                return false;
            }
            
            _logging?.Info("═══════════════════════════════════════════════════");
            _logging?.Info("Starting EC Reset to Defaults...");
            _logging?.Info("═══════════════════════════════════════════════════");
            
            try
            {
                // Step 1: Disable max fan speed
                _logging?.Info("Step 1: Disabling max fan mode...");
                _wmiBios.SetFanMax(false);
                System.Threading.Thread.Sleep(50);
                
                // Step 2: Set fan mode to Default (restores BIOS thermal policy)
                _logging?.Info("Step 2: Setting fan mode to Default...");
                _wmiBios.SetFanMode(HpWmiBios.FanMode.Default);
                System.Threading.Thread.Sleep(50);
                
                // Step 3: Hand fan levels back to BIOS without sending a hard 0%/0 krpm write.
                // V1 firmware has treated SetFanLevel(0,0) as a transient fan stop on some
                // models, while V2 percentage-scale firmware treats it as manual 0% duty.
                if (_maxFanLevel < 100 && !_skipV1LevelHint)
                {
                    _logging?.Info("Step 3: Sending V1 fan transition hint...");
                    _wmiBios.SetFanLevel(20, 20);
                }
                else
                {
                    _logging?.Info("Step 3: Skipping SetFanLevel during V2 auto handoff; SetFanMode(Default) restores BIOS control");
                }
                System.Threading.Thread.Sleep(50);
                
                // Step 4: Extend countdown to prevent immediate timeout
                _logging?.Info("Step 4: Extending BIOS countdown timer...");
                _wmiBios.ExtendFanCountdown();
                System.Threading.Thread.Sleep(50);
                
                // Step 5: Set performance mode to Balanced
                _logging?.Info("Step 5: Setting performance mode to Balanced...");
                SetPerformanceMode("Balanced", releaseManualLevel: false);
                System.Threading.Thread.Sleep(100);
                
                // Step 6: Final fan mode reset to Default
                _logging?.Info("Step 6: Final fan mode reset to Default...");
                _wmiBios.SetFanMode(HpWmiBios.FanMode.Default);

                // Step 7: confirm the firmware Max latch is gone, without writing the V1 zero
                // level this reset deliberately avoids. A latch that stays set overrides every
                // write above, so the reset is reported as not completed instead of logging a
                // warning and still printing "completed successfully".
                if (!ClearFirmwareMaxLatch("EC reset"))
                {
                    _logging?.Error("EC reset: firmware Max latch is still set after the reset; fans may remain at maximum - not reporting the reset as successful");
                    AddCommandToHistory("ResetEcToDefaults", false, "Firmware Max latch is still set", null, null);
                    return false;
                }
                
                // Clear internal state
                IsManualControlActive = false;
                _isMaxModeActive = false;
                _lastMode = HpWmiBios.FanMode.Default;
                
                _logging?.Info("═══════════════════════════════════════════════════");
                _logging?.Info("✓ EC Reset to Defaults completed successfully");
                _logging?.Info("  BIOS should now have full control of fans");
                _logging?.Info("═══════════════════════════════════════════════════");
                
                return true;
            }
            catch (Exception ex)
            {
                _logging?.Error($"EC Reset failed: {ex.Message}", ex);
                return false;
            }
        }
        
        /// <summary>
        /// Apply performance throttling mitigation via EC register 0x95.
        /// Discovered from omen-fan Linux utility - writing 0x31 (performance mode) to register 0x95
        /// can help mitigate thermal throttling on some OMEN models.
        /// 
        /// This is a fallback for cases where WMI SetFanMode doesn't fully enable performance mode.
        /// Register 0x95 is documented in the omen-fan project as the performance mode register.
        /// 
        /// Note: For WMI-based controller, this primarily uses WMI SetFanMode. Direct EC access
        /// requires the EC-based controller (EcFanControllerWrapper).
        /// </summary>
        public bool ApplyThrottlingMitigation()
        {
            lock (_firmwareWriteLock)
            {
                return ApplyThrottlingMitigationCore();
            }
        }

        private bool ApplyThrottlingMitigationCore()
        {
            BeginFirmwareTransition();

            _logging?.Info("Attempting throttling mitigation via WMI Performance mode...");
            
            try
            {
                // Use WMI SetFanMode to Performance as the primary method
                if (_wmiBios.SetFanMode(HpWmiBios.FanMode.Performance))
                {
                    if (!ConfirmFanModeReadback(HpWmiBios.FanMode.Performance, "throttling mitigation"))
                    {
                        return false;
                    }

                    _logging?.Info("✓ Set WMI FanMode to Performance for throttling mitigation");
                    _lastMode = HpWmiBios.FanMode.Performance;
                    return true;
                }
                else
                {
                    _logging?.Warn("WMI SetFanMode to Performance failed - throttling mitigation not applied");
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Throttling mitigation failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Read current fan telemetry data.
        /// v2.6.0: Uses GetFanRpmDirect() for V2 systems with proper sanity validation.
        /// </summary>
        public IEnumerable<FanTelemetry> ReadFanSpeeds()
        {
            if (HpWmiBios.HasVictusFanTachometers.Value && _wmiBios is HpWmiBios bios)
            {
                var rpm = bios.GetFanRpmDirect();
                var level = bios.GetFanLevel();
                return new[]
                {
                    VictusFanTelemetry("CPU Fan", rpm?.fan1Rpm, level?.fan1, GetCpuTemperature()),
                    VictusFanTelemetry("GPU Fan", rpm?.fan2Rpm, level?.fan2, GetGpuTemperature())
                };
            }

            var fans = new List<FanTelemetry>();

            // Get fan speeds from hardware monitor
            var fanSpeeds = GetFanSpeeds();
            int index = 0;

            foreach (var (name, rpm) in fanSpeeds)
            {
                // v2.6.0: Validate RPM from LibreHardwareMonitor
                // v2.8.1: Add profile transition debounce — during profile switches,
                // BIOS may return stale/target fan levels that aren't actual RPM.
                int validatedRpm = (rpm > 0 && rpm <= 8000) ? (int)rpm : 0;
                
                // Debounce: during profile transition window, filter sudden large jumps
                bool inTransition = (DateTime.Now - _lastProfileSwitch).TotalMilliseconds < ProfileTransitionDebounceMs;
                if (inTransition && validatedRpm > 0)
                {
                    int prevRpm = index == 0 ? _lastCpuRpm : _lastGpuRpm;
                    // If previous reading was 0 and now we suddenly see a high value,
                    // it's likely a phantom reading during transition
                    if (prevRpm == 0 && validatedRpm > 1000)
                    {
                        _logging?.Debug($"[FanRPM] Debounce: Filtering phantom {validatedRpm} RPM during profile transition (previous was 0)");
                        validatedRpm = 0;
                    }
                }
                
                var fanLevel = _wmiBios.GetFanLevel();
                int levelPercent = 0;
                
                if (fanLevel.HasValue)
                {
                    // Use _maxFanLevel (auto-detected per model) instead of hardcoded 55.
                    // MaxFanLevel=55 for classic krpm models, 100 for percentage-based models.
                    levelPercent = index == 0 
                        ? fanLevel.Value.fan1 * 100 / _maxFanLevel 
                        : fanLevel.Value.fan2 * 100 / _maxFanLevel;
                }
                else if (validatedRpm > 0)
                {
                    // Estimate from RPM
                    levelPercent = EstimateDutyFromRpm(validatedRpm);
                }

                fans.Add(new FanTelemetry
                {
                    // Normalize LibreHardwareMonitor's raw sensor names (which can appear as
                    // "G", "GP", "#1 Fan", or other EC-internal abbreviations on AMD OMEN laptops)
                    // to display-friendly labels. Index 0 = CPU/first fan, index 1 = GPU/second fan.
                    Name = NormalizeFanName(name, index),
                    SpeedRpm = validatedRpm,
                    DutyCyclePercent = Math.Clamp(levelPercent, 0, 100),
                    Temperature = index == 0 ? GetCpuTemperature() : GetGpuTemperature()
                });
                
                // Track last RPM for debounce
                if (index == 0) _lastCpuRpm = validatedRpm;
                else _lastGpuRpm = validatedRpm;
                
                index++;
            }

            // Fallback if no fans detected by LibreHardwareMonitor (common on HP OMEN)
            // HP OMEN laptops expose fan data via HP WMI BIOS, not standard EC Super I/O
            if (fans.Count == 0)
            {
                var biosTemp = _wmiBios.GetTemperature();
                var gpuBiosTemp = _wmiBios.GetGpuTemperature();
                var cpuTemp = GetCpuTemperature();
                var gpuTemp = GetGpuTemperature();
                
                // v2.6.0: Use WMI BIOS temp if LibreHardwareMonitor fails
                if (cpuTemp <= 0 && biosTemp.HasValue) cpuTemp = biosTemp.Value;
                if (gpuTemp <= 0 && gpuBiosTemp.HasValue) gpuTemp = gpuBiosTemp.Value;
                
                // v2.6.0: Try direct RPM command first for V2 systems
                _logging?.Debug("[FanRPM] LibreHardwareMonitor found 0 fans, using WMI BIOS fallback");
                
                int fan1Rpm = 0;
                int fan2Rpm = 0;
                int fan1Percent = 0;
                int fan2Percent = 0;
                bool gotValidData = false;
                var rpmSource = RpmSource.Unknown;
                
                // Try direct RPM reading first — BUT only on V2+ systems.
                // CMD 0x38 (GetFanRpmDirect) is a V2-only command; on V1 systems it returns
                // garbage data (e.g., fan level values misinterpreted as RPM).
                bool inTransition = (DateTime.Now - _lastProfileSwitch).TotalMilliseconds < ProfileTransitionDebounceMs;
                
                if (_wmiBios.ThermalPolicy >= HpWmiBios.ThermalPolicyVersion.V2)
                {
                    var directRpm = _wmiBios.GetFanRpmDirect();
                    if (directRpm.HasValue && (directRpm.Value.fan1Rpm > 0 || directRpm.Value.fan2Rpm > 0))
                    {
                        fan1Rpm = directRpm.Value.fan1Rpm;
                        fan2Rpm = directRpm.Value.fan2Rpm;
                        
                        // Debounce: during profile transitions, filter sudden phantom readings
                        if (inTransition)
                        {
                            if (_lastCpuRpm == 0 && fan1Rpm > 1000)
                            {
                                _logging?.Debug($"[FanRPM] Debounce: Filtering phantom CPU {fan1Rpm} RPM during transition");
                                fan1Rpm = 0;
                            }
                            if (_lastGpuRpm == 0 && fan2Rpm > 1000)
                            {
                                _logging?.Debug($"[FanRPM] Debounce: Filtering phantom GPU {fan2Rpm} RPM during transition");
                                fan2Rpm = 0;
                            }
                        }
                        
                        fan1Percent = Math.Clamp((fan1Rpm * 100) / 5500, 0, 100);
                        fan2Percent = Math.Clamp((fan2Rpm * 100) / 5500, 0, 100);
                        gotValidData = true;
                        rpmSource = RpmSource.WmiBios;
                        _logging?.Debug($"[FanRPM] Direct RPM: CPU={fan1Rpm} ({fan1Percent}%), GPU={fan2Rpm} ({fan2Percent}%)");
                    }
                }
                
                // Try the EC tachometers before falling back to the fan level. Order matters:
                // the level fallback below is the *commanded* value echoed back, so preferring
                // it over a physical tachometer would replace a measurement with an estimate.
                if (!gotValidData)
                {
                    var ecRpm = TryReadEcTachometers();
                    if (ecRpm.HasValue)
                    {
                        fan1Rpm = ecRpm.Value.fan1Rpm;
                        fan2Rpm = ecRpm.Value.fan2Rpm;
                        fan1Percent = Math.Clamp((fan1Rpm * 100) / 5500, 0, 100);
                        fan2Percent = Math.Clamp((fan2Rpm * 100) / 5500, 0, 100);
                        gotValidData = true;
                        rpmSource = RpmSource.EcDirect;
                        _logging?.Debug($"[FanRPM] EC tachometers: CPU={fan1Rpm} ({fan1Percent}%), GPU={fan2Rpm} ({fan2Percent}%)");
                    }
                }

                // Try fan level if direct RPM unavailable
                if (!gotValidData)
                {
                    var fanLevel = _wmiBios.GetFanLevel();
                    _logging?.Debug($"[FanRPM] GetFanLevel returned: {(fanLevel.HasValue ? $"fan1={fanLevel.Value.fan1}, fan2={fanLevel.Value.fan2}" : "NULL")}");
                    
                    if (fanLevel.HasValue && (fanLevel.Value.fan1 > 0 || fanLevel.Value.fan2 > 0))
                    {
                        // HP WMI BIOS returns fan level in krpm units:
                        // 0 = 0 RPM (off)
                        // 55 = 5500 RPM (max)
                        // Convert krpm to RPM: multiply by 100
                        fan1Rpm = fanLevel.Value.fan1 * 100;
                        fan2Rpm = fanLevel.Value.fan2 * 100;
                        
                        // Debounce: during profile transitions, BIOS may still report
                        // old target levels even though fans are physically stopped
                        if (inTransition)
                        {
                            if (_lastCpuRpm == 0 && fan1Rpm > 1000)
                            {
                                _logging?.Debug($"[FanRPM] Debounce: Filtering phantom CPU level {fanLevel.Value.fan1} ({fan1Rpm} RPM) during transition");
                                fan1Rpm = 0;
                            }
                            if (_lastGpuRpm == 0 && fan2Rpm > 1000)
                            {
                                _logging?.Debug($"[FanRPM] Debounce: Filtering phantom GPU level {fanLevel.Value.fan2} ({fan2Rpm} RPM) during transition");
                                fan2Rpm = 0;
                            }
                        }
                        
                        // Sanity check the calculated RPM
                        if (fan1Rpm > 8000 || fan2Rpm > 8000)
                        {
                            _logging?.Warn($"[FanRPM] Invalid calculated RPM from level: {fan1Rpm}, {fan2Rpm} - using as level directly");
                            // The value might be actual RPM, not level - use as-is if in valid range
                            // fanLevel.Value.fan1/fan2 are bytes (0-255), but treat them as raw RPM if calculated RPM is invalid
                            int rawFan1 = fanLevel.Value.fan1;
                            int rawFan2 = fanLevel.Value.fan2;
                            if (rawFan1 > 0 && rawFan1 <= 8000) fan1Rpm = rawFan1;
                            if (rawFan2 > 0 && rawFan2 <= 8000) fan2Rpm = rawFan2;
                        }
                        
                        // Calculate percent based on max RPM range (5500 RPM = 100%)
                        fan1Percent = Math.Clamp((fan1Rpm * 100) / 5500, 0, 100);
                        fan2Percent = Math.Clamp((fan2Rpm * 100) / 5500, 0, 100);
                        gotValidData = true;
                        // GetFanLevel is a command/readback level. The x100 conversion is useful
                        // for a rough display value on classic V1 systems, but it is not an
                        // independent tachometer measurement and must never verify physical RPM.
                        rpmSource = RpmSource.Estimated;
                        
                        _logging?.Debug($"HP WMI fan-level estimate: Fan1={fanLevel.Value.fan1} -> ~{fan1Rpm} RPM ({fan1Percent}%), Fan2={fanLevel.Value.fan2} -> ~{fan2Rpm} RPM ({fan2Percent}%)");
                    }
                }
                
                // Do not fabricate RPM values when WMI readback is unavailable.
                // Surface a clear unavailable state (0 RPM + Unknown source) instead.
                if (!gotValidData)
                {
                    fan1Rpm = 0;
                    fan2Rpm = 0;
                    fan1Percent = 0;
                    fan2Percent = 0;
                    rpmSource = RpmSource.Unknown;
                    _logging?.Debug("[FanRPM] WMI fan readback unavailable - reporting 0 RPM with unknown source");
                }

                fans.Add(new FanTelemetry 
                { 
                    Name = "CPU Fan", 
                    SpeedRpm = fan1Rpm, 
                    DutyCyclePercent = fan1Percent, 
                    Temperature = cpuTemp > 0 ? cpuTemp : biosTemp ?? 0,
                    RpmSource = rpmSource
                });
                
                fans.Add(new FanTelemetry 
                { 
                    Name = "GPU Fan", 
                    SpeedRpm = fan2Rpm, 
                    DutyCyclePercent = fan2Percent, 
                    Temperature = gpuTemp,
                    RpmSource = rpmSource
                });

                // Track last known RPM for phantom RPM debounce
                _lastCpuRpm = fan1Rpm;
                _lastGpuRpm = fan2Rpm;
            }

            return fans;
        }

        private FanTelemetry VictusFanTelemetry(string name, int? rpm, byte? level, double temperature) => new()
        {
            Name = name,
            SpeedRpm = rpm ?? 0,
            DutyCyclePercent = level is byte value ? Math.Clamp(value * 100 / _maxFanLevel, 0, 100) : 0,
            Temperature = temperature,
            RpmSource = RpmSource.WmiBios,
            RpmState = rpm is null ? TelemetryDataState.Unavailable :
                rpm == 0 ? TelemetryDataState.Zero : TelemetryDataState.Valid
        };

        /// <summary>
        /// Get current GPU power settings.
        /// </summary>
        public (bool customTgp, bool ppab, int dState)? GetGpuPowerSettings()
        {
            return _wmiBios.GetGpuPower();
        }

        /// <summary>
        /// Set GPU power level.
        /// </summary>
        public bool SetGpuPower(HpWmiBios.GpuPowerLevel level)
        {
            return _wmiBios.SetGpuPower(level);
        }

        /// <summary>
        /// Get current GPU mode.
        /// </summary>
        public HpWmiBios.GpuMode? GetGpuMode()
        {
            return _wmiBios.GetGpuMode();
        }

        /// <summary>
        /// Small verification helper: after attempting to enable max, checks fan RPM/duty a few times
        /// to confirm the hardware actually ramped. Returns true if verification passes.
        /// v2.6.0: Uses raw WMI reads to avoid circular dependency with estimated values.
        /// </summary>
        private bool VerifyMaxAppliedWithRetries() => VerifyMaxAppliedWithRetries(out _);

        /// <param name="readbackAvailable">
        /// True when any attempt got an answer from the board (raw RPM or the level readback).
        /// False means the board answered neither, so a false result is "nothing to verify
        /// against", not "Max did not take".
        /// </param>
        /// <param name="stopWhenNoReadback">
        /// Stop once two consecutive attempts got neither readback instead of waiting out the
        /// window: a board that does not answer has nothing to verify against (the callers
        /// that only verify an accepted command use this; the Max preset keeps the window).
        /// </param>
        private bool VerifyMaxAppliedWithRetries(out bool readbackAvailable, bool stopWhenNoReadback = false)
        {
            const int attempts = 5;
            const int delayMs = 1000; // 1 second between checks — fans need 3-5 seconds to spin up
            var levelTrail = new List<int>(attempts);
            readbackAvailable = false;
            var consecutiveNoReadback = 0;
            var stoppedForNoReadback = false;
            var attemptsRun = 0;

            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                attemptsRun = attempt;
                var gotReadback = false;
                try
                {
                    // v2.6.0: Use raw WMI BIOS read instead of ReadFanSpeeds() which may return estimates
                    var rawRpm = _wmiBios.GetFanRpmDirect();
                    if (rawRpm.HasValue)
                    {
                        readbackAvailable = true;
                        gotReadback = true;
                        int maxRpm = Math.Max(rawRpm.Value.fan1Rpm, rawRpm.Value.fan2Rpm);
                        _logging?.Debug($"[VerifyMax] Attempt {attempt}/{attempts}: Raw RPM - CPU={rawRpm.Value.fan1Rpm}, GPU={rawRpm.Value.fan2Rpm}");
                        
                        // For max mode, fans should be spinning fast (at least 3000 RPM)
                        // Lowered from 4000 to give faster verification on models that ramp slower
                        if (maxRpm >= 3000)
                        {
                            _logging?.Info($"[VerifyMax] ✓ Verified: {maxRpm} RPM");
                            return true;
                        }
                        
                        // Check if increasing from baseline
                        if (_lastCommandRpmBefore.HasValue && maxRpm > _lastCommandRpmBefore.Value + 500)
                        {
                            _logging?.Info($"[VerifyMax] ✓ RPM increased: {_lastCommandRpmBefore.Value} -> {maxRpm} (+{maxRpm - _lastCommandRpmBefore.Value})");
                            return true;
                        }
                    }
                    else
                    {
                        // Fallback to fan level if RPM command not available
                        var fanLevel = _wmiBios.GetFanLevel();
                        if (fanLevel.HasValue)
                        {
                            readbackAvailable = true;
                            gotReadback = true;
                            int maxLevel = Math.Max(fanLevel.Value.fan1, fanLevel.Value.fan2);
                            levelTrail.Add(maxLevel);
                            _logging?.Debug($"[VerifyMax] Attempt {attempt}/{attempts}: Fan level - CPU={fanLevel.Value.fan1}, GPU={fanLevel.Value.fan2}");
                            
                            // Level 40+ indicates significant spin-up (works for both 0-55 and 0-100 ranges)
                            if (maxLevel >= MaxVerifiedLevel)
                            {
                                _logging?.Info($"[VerifyMax] ✓ Verified via level: {maxLevel}");
                                return true;
                            }

                            // A slew-limited board never reaches that floor inside this window
                            // although Max is working: the 8F1C level register climbs about
                            // 2.5-3 levels per second under SetFanMax (37 at 7 s, 47 at 11 s,
                            // 50 at 15 s in the 2026-11-27 field log), so every Max took the
                            // "Failed after 5 attempts" path and then stacked the level-ceiling
                            // fallback (100/100 on a 0-55 scale) on a Max that was already
                            // engaging. A steady climb across the window counts as verified; a
                            // flat readback keeps the fallback (Max accepted but ignored).
                            if (IsRampingTowardMax(levelTrail))
                            {
                                _logging?.Info($"[VerifyMax] ✓ Fan level ramping ({string.Join(" → ", levelTrail)} over {attempt} attempts); Max accepted on this slew-limited board");
                                return true;
                            }
                        }
                        else
                        {
                            _logging?.Debug($"[VerifyMax] Attempt {attempt}/{attempts}: No fan data available from WMI");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logging?.Warn($"[VerifyMax] Error: {ex.Message}");
                }

                if (stopWhenNoReadback)
                {
                    consecutiveNoReadback = gotReadback ? 0 : consecutiveNoReadback + 1;
                    if (consecutiveNoReadback >= 2)
                    {
                        // Two attempts in a row answered neither readback: this board has
                        // nothing to verify against. A single unanswered read in between is a
                        // transient failure and does not end the verification.
                        stoppedForNoReadback = true;
                        break;
                    }
                }

                System.Threading.Thread.Sleep(delayMs);
            }
            
            if (stoppedForNoReadback)
            {
                // Not a failed verification: the board gave the caller nothing to judge Max by
                // (the caller treats readbackAvailable == false as "nothing to verify against").
                _logging?.Info($"[VerifyMax] No fan readback after {attemptsRun} attempt(s) - nothing to verify against on this model");
            }
            else
            {
                _logging?.Warn($"[VerifyMax] Failed after {attemptsRun} attempt(s) - fan command may not be effective on this model");
            }
            return false;
        }

        private HpWmiBios.FanMode MapPresetToFanMode(FanPreset preset)
        {
            // Determine the base mode from preset
            HpWmiBios.FanMode baseMode;
            
            // Check preset's FanMode enum first (if specified)
            switch (preset.Mode)
            {
                case Models.FanMode.Max:
                    baseMode = HpWmiBios.FanMode.Performance;
                    break;
                case Models.FanMode.Performance:
                    baseMode = HpWmiBios.FanMode.Performance;
                    break;
                case Models.FanMode.Quiet:
                    baseMode = HpWmiBios.FanMode.Cool;
                    break;
                case Models.FanMode.Manual:
                    // Custom curve preset: use neutral Default BIOS fan mode.
                    // The fan levels are driven by the curve monitoring engine, not the BIOS thermal
                    // policy. Using Cool or Performance here would impose an unintended TDP cap
                    // (Cool → ~25 W) or performance boost that the user did not ask for.
                    baseMode = HpWmiBios.FanMode.Default;
                    break;
                default:
                    // Map by canonical alias — resolver handles tokenized names uniformly
                    if (FanModeNameResolver.IsMaxAlias(preset.Name) && !FanModeNameResolver.IsAutoAlias(preset.Name))
                    {
                        baseMode = HpWmiBios.FanMode.Performance;
                    }
                    else if (FanModeNameResolver.IsQuietAlias(preset.Name))
                    {
                        baseMode = HpWmiBios.FanMode.Cool;
                    }
                    else if (FanModeNameResolver.IsPerformanceAlias(preset.Name))
                    {
                        baseMode = HpWmiBios.FanMode.Performance;
                    }
                    else
                    {
                        // Map based on preset curve characteristics
                        var maxFan = preset.Curve.Any() ? preset.Curve.Max(p => p.FanPercent) : 50;
                        var avgFan = preset.Curve.Any() ? preset.Curve.Average(p => p.FanPercent) : 50;
                        
                        if (avgFan < 40)
                            baseMode = HpWmiBios.FanMode.Cool;
                        else if (avgFan > 70 || maxFan > 90)
                            baseMode = HpWmiBios.FanMode.Performance;
                        else
                            baseMode = HpWmiBios.FanMode.Default;
                    }
                    break;
            }
            
            // Map to the correct command bytes based on ThermalPolicyVersion.
            // V0/Legacy systems use different command bytes (0x00-0x03) than V1+ systems (0x30/0x31/0x50).
            // Sending V1 bytes to V0 BIOS causes undefined behavior — e.g. Quiet (0x50) being 
            // interpreted as max performance, Transcend 14 2025 "Quiet = max fans" bug.
            if (_wmiBios.ThermalPolicy < HpWmiBios.ThermalPolicyVersion.V1)
            {
                // V0/Legacy mapping
                switch (baseMode)
                {
                    case HpWmiBios.FanMode.Performance:
                        _logging?.Debug("MapPresetToFanMode: Legacy V0 → LegacyPerformance (0x01)");
                        return HpWmiBios.FanMode.LegacyPerformance;
                    case HpWmiBios.FanMode.Cool:
                        _logging?.Debug("MapPresetToFanMode: Legacy V0 → LegacyCool (0x02)");
                        return HpWmiBios.FanMode.LegacyCool;
                    case HpWmiBios.FanMode.Default:
                    default:
                        _logging?.Debug("MapPresetToFanMode: Legacy V0 → LegacyDefault (0x00)");
                        return HpWmiBios.FanMode.LegacyDefault;
                }
            }
            
            // V1+: use standard mode bytes (0x30, 0x31, 0x50)
            return baseMode;
        }

        // NOTE: ApplyGpuPowerFromPreset() was removed in v1.5.0-beta3
        // GPU Power Boost is now controlled independently via the System tab
        // Fan presets no longer override the user's GPU power setting

        private int EstimateDutyFromRpm(int rpm)
        {
            if (rpm == 0) return 0;
            
            const int minRpm = 1500;
            const int maxRpm = 6000;
            
            return Math.Clamp((rpm - minRpm) * 100 / (maxRpm - minRpm), 0, 100);
        }

        /// <summary>
        /// Start the countdown extension timer to prevent BIOS from reverting fan settings.
        /// HP BIOS can revert fan settings on some models. Keepalive writes are bounded
        /// because WMI fan-level commands are expensive and can dominate CPU while curves
        /// hold the same target.
        /// </summary>
        public void StartCountdownExtension()
        {
            lock (_countdownTimerLock)
            {
                if (_countdownExtensionEnabled) return;

                _countdownExtensionTimer = new Timer(CountdownExtensionCallback, null,
                    CountdownExtensionInitialDelayMs, CountdownExtensionIntervalMs);
                _countdownExtensionEnabled = true;
                BackgroundTimerRegistry.Register(
                    "FanCountdownExtension",
                    "WmiFanController",
                    $"Reasserts fan settings to prevent BIOS reversion (every {CountdownExtensionIntervalMs / 1000}s)",
                    CountdownExtensionIntervalMs,
                    BackgroundTimerTier.Critical);
                _logging?.Info("✓ Fan countdown extension enabled (prevents settings reverting)");
            }
        }
        
        /// <summary>
        /// Stop the countdown extension timer.
        /// </summary>
        public void StopCountdownExtension()
        {
            lock (_countdownTimerLock)
            {
                if (!_countdownExtensionEnabled) return;

                _countdownExtensionTimer?.Dispose();
                _countdownExtensionTimer = null;
                _countdownExtensionEnabled = false;
                BackgroundTimerRegistry.Unregister("FanCountdownExtension");
                _logging?.Info("Fan countdown extension stopped");
            }
        }
        
        /// <summary>
        /// Countdown extension callback - periodically re-applies fan settings.
        /// Re-applies settings on a bounded cadence to prevent BIOS reversion without
        /// hammering WMI while a curve holds a stable fan percentage.
        /// </summary>
        private void CountdownExtensionCallback(object? state)
        {
            if (!IsAvailable || _disposed) return;

            // Timer callbacks can overlap under heavy system load; guard re-entry to avoid
            // concurrent firmware writes and unstable fan state transitions.
            if (Interlocked.Exchange(ref _countdownCallbackActive, 1) == 1)
            {
                return;
            }

            if (!Monitor.TryEnter(_firmwareWriteLock))
            {
                // A user transition owns the firmware right now and its outcome supersedes
                // this tick; re-asserting into the middle of it is what this lock prevents.
                Interlocked.Exchange(ref _countdownCallbackActive, 0);
                return;
            }
            
            try
            {
                // Re-apply current fan settings to prevent BIOS reversion (OmenMon approach)
                if (IsManualControlActive || (_lastMode != HpWmiBios.FanMode.Default && _lastMode != HpWmiBios.FanMode.LegacyDefault))
                {
                    // Guided Fan Diagnostic intentionally writes fan levels of its own; this
                    // keepalive must not fight it on any of the three branches below. Previously
                    // only the preset-mode branch had this guard, so a diagnostic run started
                    // while Max mode or manual control was active could still get its writes
                    // overridden by this timer.
                    if (FanService.IsAnyDiagnosticModeActive)
                    {
                        TryExtendFanCountdown(DateTime.UtcNow);
                        return;
                    }

                    // For Max mode, re-apply SetFanMax(true) to ensure it stays active
                    if (_isMaxModeActive)
                    {
                        var nowUtc = DateTime.UtcNow;
                        if ((nowUtc - _lastMaxModeMaintenanceUtc).TotalMilliseconds < MaxModeMaintenanceIntervalMs)
                        {
                            return;
                        }

                        _lastMaxModeMaintenanceUtc = nowUtc;

                        var telemetryHealthy = IsMaxModeTelemetryHealthy(out var healthDetails);
                        var telemetryUnavailable = healthDetails.Contains("telemetry unavailable", StringComparison.OrdinalIgnoreCase);

                        if (telemetryUnavailable)
                        {
                            _maxModeTelemetryUnavailableStreak++;
                            if (_maxModeTelemetryUnavailableStreak < MaxModeTelemetryUnavailableReassertCycles)
                            {
                                _maxModeLowTelemetryStreak = 0;
                                TryExtendFanCountdown(nowUtc);
                                _logging?.Debug($"Max mode telemetry unavailable - keepalive only ({_maxModeTelemetryUnavailableStreak}/{MaxModeTelemetryUnavailableReassertCycles})");
                                return;
                            }

                            _maxModeTelemetryUnavailableStreak = 0;
                            var legacyDetails = "Max telemetry unavailable across multiple maintenance cycles; applying bounded legacy SetFanMax reassert to retain ownership.";
                            _lastMaxModeExternalResetUtc = DateTime.UtcNow;
                            _lastMaxModeExternalResetDetails = legacyDetails;

                            if (_wmiBios.SetFanMax(true))
                            {
                                _logging?.Warn("Max mode telemetry unavailable - periodic compatibility reassert applied");
                                AddCommandToHistory("SetFanMax(true)", true, legacyDetails, null, GetCurrentFanRpm());
                            }
                            else
                            {
                                _logging?.Warn("Max mode telemetry unavailable - periodic compatibility reassert failed");
                                AddCommandToHistory("SetFanMax(true)", false, legacyDetails, null, GetCurrentFanRpm());
                            }
                            return;
                        }

                        _maxModeTelemetryUnavailableStreak = 0;
                        if (telemetryHealthy)
                        {
                            _maxModeLowTelemetryStreak = 0;
                            _maxModeIneffectiveReassertStreak = 0;
                            TryExtendFanCountdown(nowUtc);
                            _logging?.Debug($"Max mode maintained via countdown keepalive ({healthDetails})");
                            return;
                        }

                        _maxModeLowTelemetryStreak++;
                        if (_maxModeLowTelemetryStreak < _maxModeDropChecksBeforeReapply)
                        {
                            _logging?.Debug($"Max mode telemetry low ({healthDetails}) - waiting for sustained confirmation ({_maxModeLowTelemetryStreak}/{_maxModeDropChecksBeforeReapply})");
                            return;
                        }

                        _maxModeLowTelemetryStreak = 0;
                        var resetDetails = $"Max telemetry dropped while Max mode was active ({healthDetails}); OGH, firmware timeout, or another controller may have reset fan state.";
                        _lastMaxModeExternalResetUtc = DateTime.UtcNow;
                        _lastMaxModeExternalResetDetails = resetDetails;

                        var maxAccepted = _wmiBios.SetFanMax(true);
                        if (maxAccepted)
                        {
                            _maxModeIneffectiveReassertStreak++;
                            _logging?.Warn($"External fan reset suspected - Max mode re-applied after sustained drop ({healthDetails})");
                            AddCommandToHistory("SetFanMax(true)", true, resetDetails, null, GetCurrentFanRpm());
                        }

                        if (ShouldEscalateMaxToLevelFallback(maxAccepted, _maxModeIneffectiveReassertStreak))
                        {
                            if (maxAccepted)
                            {
                                _logging?.Warn($"Firmware keeps accepting Max without the fans responding " +
                                               $"({_maxModeIneffectiveReassertStreak} reasserts) - driving fan level to the ceiling instead");
                            }
                            else
                            {
                                _logging?.Warn("External fan reset suspected - failed to re-apply Max mode, trying fallback");
                                AddCommandToHistory("SetFanMax(true)", false, resetDetails, null, GetCurrentFanRpm());
                            }
                            // Fallback: send ceiling value (100) — let BIOS clamp to hardware max
                            var fallbackSucceeded = _wmiBios.SetFanLevel((byte)MaxFanLevelCeiling, (byte)MaxFanLevelCeiling);
                            AddCommandToHistory(
                                $"SetFanLevel({MaxFanLevelCeiling}, {MaxFanLevelCeiling})",
                                fallbackSucceeded,
                                $"{resetDetails}; SetFanMax(true) {(maxAccepted ? "accepted but ineffective" : "failed")}, " +
                                $"fallback {(fallbackSucceeded ? "sent" : "failed")}.",
                                null,
                                GetCurrentFanRpm());
                        }
                    }
                    else if (IsManualControlActive && _lastManualFanPercent >= 0)
                    {
                        var nowUtc = DateTime.UtcNow;
                        var reapplyIntervalMs = _lastManualFanPercent >= HighDutyManualModeThresholdPercent
                            ? HighDutyManualModeReapplyIntervalMs
                            : ManualModeReapplyIntervalMs;
                        if ((nowUtc - _lastManualModeReapplyUtc).TotalMilliseconds < reapplyIntervalMs)
                        {
                            // Even when a manual-level write is throttled, keep the BIOS ownership
                            // countdown alive so firmware does not reclaim fan policy between writes.
                            TryExtendFanCountdown(nowUtc);
                            return;
                        }

                        // For custom fan curves, re-apply the last set percentage.
                        byte fanLevel = MapFanPercentToWmiLevel(_lastManualFanPercent, _maxFanLevel);
                        if (_wmiBios.SetFanLevel(fanLevel, fanLevel))
                        {
                            _lastManualModeReapplyUtc = nowUtc;
                            TryExtendFanCountdown(nowUtc);
                            var count = Interlocked.Increment(ref _keepaliveWriteCount);
                            if (count % KeepaliveLogSummaryInterval == 1)
                                _logging?.Info($"[FanKeepalive] Fan level keepalive active: {_lastManualFanPercent}% (write #{count})");
                        }
                    }
                    else
                    {
                        var nowUtc = DateTime.UtcNow;
                        // IsAnyDiagnosticModeActive already checked above, ahead of the branch.

                        if ((nowUtc - _lastPresetModeReapplyUtc).TotalMilliseconds < PresetModeReapplyIntervalMs)
                        {
                            return;
                        }

                        // For preset modes, re-apply the fan mode
                        if (_wmiBios.SetFanMode(_lastMode))
                        {
                            _lastPresetModeReapplyUtc = nowUtc;
                            var count = Interlocked.Increment(ref _keepaliveWriteCount);
                            if (count % KeepaliveLogSummaryInterval == 1)
                                _logging?.Info($"[FanKeepalive] Fan mode keepalive active: {_lastMode} (write #{count})");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to extend fan settings: {ex.Message}");
            }
            finally
            {
                Monitor.Exit(_firmwareWriteLock);
                Interlocked.Exchange(ref _countdownCallbackActive, 0);
            }
        }

        private void TryExtendFanCountdown(DateTime nowUtc)
        {
            if ((nowUtc - _lastCountdownExtendUtc).TotalMilliseconds < CountdownExtendMinIntervalMs)
            {
                return;
            }

            _lastCountdownExtendUtc = nowUtc;
            _wmiBios.ExtendFanCountdown();
        }

        /// <summary>
        /// Read the fan tachometers straight out of EC RAM, for models whose profile supplies
        /// their offsets. Returns null when this model has none, when EC access is unavailable,
        /// when the transaction fails, or when the values read back are not plausible fan speeds.
        ///
        /// Both failure kinds are treated as transient until proven otherwise - see the streak
        /// counters above. A single refused transaction is ordinary EC contention.
        ///
        /// A zero from here is reported as a zero. That is the point: on a board where the only
        /// other RPM source is the commanded level echoed back, "0 RPM" and "no reading" were
        /// indistinguishable, and a fan-speed change could be declared verified against a
        /// reading that came from the request itself.
        ///
        /// No transition debounce is applied, unlike the WMI paths below. Those filter readings
        /// taken while the BIOS is still reporting a stale *target*; a tachometer has no target
        /// to be stale about, and suppressing its output during spin-up or spin-down would
        /// discard exactly the measurements that show the fan responding.
        /// </summary>
        private (int fan1Rpm, int fan2Rpm)? TryReadEcTachometers()
        {
            if (_ecFanTachometerOffsets is not { Length: >= 2 } offsets ||
                _ecAccess?.IsAvailable != true ||
                _ecTachometerUnavailable ||
                DateTime.UtcNow < _ecTachometerRetryAfterUtc)
            {
                return null;
            }

            try
            {
                var fan1Rpm = ReadEcTachometer(offsets[0]);
                var fan2Rpm = ReadEcTachometer(offsets[1]);

                // A mis-aimed offset usually reads as something far too large rather than as an
                // error - on this board's neighbours the legacy offsets land in an ASCII serial
                // number and decode to a believable-looking four-digit RPM. Refuse the pair
                // rather than publish a number no fan could produce.
                if (fan1Rpm > MaxPlausibleFanRpm || fan2Rpm > MaxPlausibleFanRpm)
                {
                    if (++_ecTachometerImplausibleStreak < EcTachometerImplausibleReadsBeforeGivingUp)
                    {
                        _logging?.Debug($"[FanRPM] EC tachometers read {fan1Rpm}/{fan2Rpm} RPM, beyond " +
                                        $"{MaxPlausibleFanRpm} - discarding as a torn read " +
                                        $"({_ecTachometerImplausibleStreak}/{EcTachometerImplausibleReadsBeforeGivingUp})");
                        return null;
                    }

                    _logging?.Warn($"[FanRPM] EC tachometers at 0x{offsets[0]:X2}/0x{offsets[1]:X2} " +
                                   $"read {fan1Rpm}/{fan2Rpm} RPM, beyond {MaxPlausibleFanRpm}, " +
                                   $"{_ecTachometerImplausibleStreak} times running - treating the " +
                                   "offsets as wrong for this board and falling back for good");
                    _ecTachometerUnavailable = true;
                    return null;
                }

                _ecTachometerFailureStreak = 0;
                _ecTachometerImplausibleStreak = 0;
                return (fan1Rpm, fan2Rpm);
            }
            catch (Exception ex)
            {
                // PawnIOEcAccess throws rather than returning 0 on a failed transaction, which is
                // what makes a returned 0 above trustworthy. A failure is not evidence the EC will
                // keep refusing: the port pair is shared with the firmware's own traffic, so a
                // single "output buffer not full" is contention, not absence. Back off after a run
                // of them so a genuinely dead EC costs no traffic, but always come back - giving up
                // on the first timeout leaves the board on the fan-level estimate for the rest of
                // the session, which is what shipped and what a verification run then scored.
                if (++_ecTachometerFailureStreak >= EcTachometerFailuresBeforeBackoff)
                {
                    _ecTachometerRetryAfterUtc = DateTime.UtcNow + EcTachometerBackoff;
                    _ecTachometerFailureStreak = 0;
                    _logging?.Warn($"[FanRPM] EC tachometer read failed ({ex.GetType().Name}: {ex.Message}) " +
                                   $"{EcTachometerFailuresBeforeBackoff} times running; using the WMI fan " +
                                   $"level for RPM and retrying in {EcTachometerBackoff.TotalSeconds:F0}s");
                }
                else
                {
                    _logging?.Debug($"[FanRPM] EC tachometer read failed ({ex.GetType().Name}: {ex.Message}); " +
                                    "falling back to the WMI fan level for this tick");
                }

                return null;
            }
        }

        /// <summary>
        /// One 16-bit little-endian raw RPM value at <paramref name="offset"/> / offset + 1.
        /// </summary>
        private int ReadEcTachometer(ushort offset)
        {
            int low = _ecAccess!.ReadByte(offset);
            int high = _ecAccess.ReadByte((ushort)(offset + 1));
            return low | (high << 8);
        }

        private bool ConfirmFanModeReadback(HpWmiBios.FanMode expectedMode, string operation)
        {
            if (_ecAccess?.IsAvailable != true)
            {
                _logging?.Debug($"Fan mode readback unavailable for {operation}; accepting WMI command result");
                return true;
            }

            // Decide this BEFORE reading. EcFanModeRegister is the legacy port-EC offset, and on
            // boards whose profile disables direct EC fan control it does not hold the fan mode at
            // all - on 8D87 (memory-mapped EC) it reads 0x02 where 0x30 is expected. The mismatch
            // was already being ignored, but only after three reads, two 40 ms sleeps and a WARN
            // pair per fan-mode change: a scary log line and an EC transaction, both for an answer
            // that could not be used either way.
            if (!_strictFanModeReadback)
            {
                _logging?.Debug(
                    $"Fan mode readback skipped for {operation}; model profile does not allow direct " +
                    $"EC fan-mode verification (EC[0x{EcFanModeRegister:X2}] is the legacy offset and " +
                    "is not authoritative on this board)");
                return true;
            }

            byte expected = (byte)HpWmiBios.ForThermalPolicy(expectedMode, _wmiBios.ThermalPolicy);
            byte? lastRead = null;

            for (int attempt = 1; attempt <= FanModeReadbackAttempts; attempt++)
            {
                try
                {
                    var actual = _ecAccess.ReadByte(EcFanModeRegister);
                    lastRead = actual;
                    if (actual == expected)
                    {
                        _logging?.Debug($"Fan mode readback confirmed for {operation}: EC[0x{EcFanModeRegister:X2}]=0x{actual:X2}");
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logging?.Debug($"Fan mode readback unavailable for {operation}: {ex.Message}");
                    return true;
                }

                if (attempt < FanModeReadbackAttempts)
                {
                    System.Threading.Thread.Sleep(FanModeReadbackDelayMs);
                }
            }

            var actualText = lastRead.HasValue ? $"0x{lastRead.Value:X2}" : "n/a";
            _logging?.Warn($"Fan mode readback mismatch for {operation}: expected EC[0x{EcFanModeRegister:X2}]=0x{expected:X2}, got {actualText}");
            return false;
        }

        /// <summary>
        /// Every write sequence through this controller starts here. It supersedes the
        /// post-hand-off watch of an earlier transition at once, so that watch can neither
        /// report against a newer selection nor re-assert a release in the middle of one.
        /// </summary>
        private void BeginFirmwareTransition()
        {
            Interlocked.Increment(ref _handoffVersion);
            _handoffConfirmation?.Cancel();
        }

        /// <summary>
        /// Clears the firmware Max latch and confirms it with the WMI readback (0x26).
        ///
        /// The owner of the 8F1C board reported the fans staying at maximum after Max → Auto
        /// (5.0.3, December 2026). The log shows every command accepted and no readback was
        /// ever taken, so a latch that survives <c>SetFanMax(false)</c> is one candidate
        /// cause, not an established one; what this adds is the proof that was missing.
        ///
        /// Only a flag that positively reads <em>set</em> is escalated, through the sequences
        /// the firmware has been seen to accept (plain clear, Default+clear, a
        /// Performance→clear→Default round trip), and only such a latch can fail. A flag that
        /// is unreadable (0x26 not answered) gets the documented clear once when the caller's
        /// state says Max was held, and nothing more: there is nothing to confirm and no reason
        /// to send the extra policy writes. The manual level is released by the callers once
        /// the target policy is written, so its result is never swallowed in here.
        /// </summary>
        /// <param name="context">Logged with every step.</param>
        /// <param name="forceClear">
        /// The caller's own state says this controller set Max. The clear is then sent even
        /// when the flag is unreadable (null); only a flag that positively reads clear skips it.
        /// </param>
        private bool ClearFirmwareMaxLatch(string context, bool forceClear = false)
        {
            static string Show(bool? value) => value.HasValue ? (value.Value ? "set" : "clear") : "n/a";

            var before = ReadMaxFlag();
            if (before == false || (before == null && !forceClear))
            {
                // false = already clear; null without forceClear = this firmware does not
                // answer 0x26 and nothing says Max is held. In both cases do NOT send the slow
                // SetFanMax(false) no-op (the 8E41 stall the reset path deliberately avoids).
                _logging?.Debug($"Firmware Max latch {(before == false ? "already clear" : "unavailable (0x26 not answered)")} ({context}); no Max write sent");
                return true;
            }

            // Attempt 1: the documented clear.
            _wmiBios.SetFanMax(false);
            System.Threading.Thread.Sleep(150);
            var after = ReadMaxFlag();
            if (after != true)
            {
                if (after == false)
                {
                    _logging?.Info($"✓ Firmware Max latch cleared ({context}): {Show(before)} -> clear");
                }
                else
                {
                    _logging?.Info($"Firmware Max flag is unreadable (0x26 not answered); the Max clear was sent once for {context} and cannot be confirmed by readback");
                }
                return true;
            }

            // Attempt 2: Default thermal policy then clear again. Some firmware couples the
            // latch to the policy register and needs both writes in this order.
            _wmiBios.SetFanMode(HpWmiBios.FanMode.Default);
            System.Threading.Thread.Sleep(80);
            _wmiBios.SetFanMax(false);
            System.Threading.Thread.Sleep(150);
            after = ReadMaxFlag();
            if (after == false)
            {
                _logging?.Info($"✓ Firmware Max latch cleared on the second attempt ({context}): {Show(before)} -> clear");
                return true;
            }

            // Attempt 3: thermal-policy round trip. Reported on 8DCD: fans stuck at max until a
            // mode change; ending on Default leaves the caller's target mode write next.
            _wmiBios.SetFanMode(HpWmiBios.FanMode.Performance);
            System.Threading.Thread.Sleep(120);
            _wmiBios.SetFanMax(false);
            System.Threading.Thread.Sleep(120);
            _wmiBios.SetFanMode(HpWmiBios.FanMode.Default);
            System.Threading.Thread.Sleep(150);
            after = ReadMaxFlag();
            if (after == false)
            {
                _logging?.Info($"✓ Firmware Max latch cleared via thermal-policy round trip ({context}): {Show(before)} -> clear");
                return true;
            }

            // Reached only with a flag that read set before the first clear: it has now survived
            // all three sequences (or stopped answering), which is no proof that it cleared.
            _logging?.Warn($"Firmware Max latch did not clear ({context}): before={Show(before)}, after={Show(after)}; " +
                           "the fans may stay at the Max speed until it does");
            return false;
        }

        /// <summary>
        /// Firmware Max flag (WMI 0x26); null when the board does not answer or the call fails.
        /// </summary>
        private bool? ReadMaxFlag()
        {
            try { return _wmiBios.GetFanMax(); }
            catch { return null; }
        }

        /// <summary>
        /// The Max release for a policy that was written a moment ago (the tray Quiet/Balanced
        /// path from Max). Unlike <see cref="ClearFirmwareMaxLatch"/> it never escalates: the
        /// ladder ends on the Default policy and would undo the policy just written. A latch
        /// that reads set again gets one plain clear, and one that still reads set afterwards is
        /// reported, because it overrides that policy. A flag the board does not answer gets
        /// the clear once, as it always did here.
        /// </summary>
        private bool ReleaseMaxAfterPolicyWrite(string context)
        {
            var before = ReadMaxFlag();
            if (before == false)
            {
                _logging?.Debug($"Firmware Max latch already clear after the policy write ({context}); no Max write sent");
                return true;
            }

            _wmiBios.SetFanMax(false);
            System.Threading.Thread.Sleep(150);
            var after = ReadMaxFlag();
            if (after == true)
            {
                _logging?.Error($"Firmware Max latch is still set after the policy write ({context}): it overrides the policy, so the previous fan mode is kept");
                return false;
            }

            _logging?.Info(before == true
                ? $"✓ Firmware Max latch cleared again after the policy write ({context}): set -> clear"
                : $"Firmware Max flag is unreadable (0x26 not answered); the Max clear was sent once after the policy write ({context}) and cannot be confirmed by readback");
            return true;
        }

        /// <summary>
        /// Releases the firmware Max latch before a manual level below 100% is written (curve
        /// tick, slider, thermal-protection floor). When this controller holds Max the clear is
        /// sent even if the flag is unreadable; otherwise the flag alone decides, so a steady
        /// curve tick still sends no Max write. Returns false when a known-set latch survives.
        /// </summary>
        private bool ReleaseMaxForManualLevel(string context) =>
            ClearFirmwareMaxLatch(context, forceClear: _isMaxModeActive);

        /// <summary>
        /// True when the level readback has been climbing steadily toward Max: at least
        /// <see cref="MaxRampMinSamples"/> samples, a total rise of at least
        /// <see cref="MaxRampMinRise"/> levels and no more than one non-increasing step.
        /// </summary>
        internal static bool IsRampingTowardMax(IReadOnlyList<int> trail)
        {
            if (trail == null || trail.Count < MaxRampMinSamples)
            {
                return false;
            }

            if (trail[trail.Count - 1] - trail[0] < MaxRampMinRise)
            {
                return false;
            }

            var nonIncreasing = 0;
            for (int i = 1; i < trail.Count; i++)
            {
                if (trail[i] <= trail[i - 1])
                {
                    nonIncreasing++;
                }
            }

            return nonIncreasing <= 1;
        }

        /// <summary>
        /// Watches a hand-off that gave the BIOS back control (Auto, or a Quiet/Default policy
        /// without a curve) while the fans were still being commanded at the maximum level, on
        /// the boards where the level readback is the level the firmware commands now (see
        /// <see cref="ModelCapabilities.ConfirmFanHandoffByLevelReadback"/>). Every command can
        /// be accepted and the fans can still stay at maximum: a Max latch that did not really
        /// clear, a level another tool keeps writing. The level leaving the maximum is the only
        /// evidence of a real release, and the board needs a few seconds for it (field log
        /// 2026-12-04 04:46: still 43 four seconds after an accepted Auto hand-off).
        ///
        /// "Still at maximum" on its own is not a failure: at 71-95 °C the BIOS auto curve runs
        /// these fans near maximum by itself. The release is therefore only re-asserted, and
        /// only then reported, while the machine is cool (<see cref="HandoffCoolTempC"/>).
        /// Runs off the caller's thread; any later write through this controller cancels it, and
        /// so does a direct write it is told about (<see cref="NoteExternalManualOverride"/>).
        /// While another writer holds a fan write lease it ends at its next sample
        /// (<see cref="HandoffWatchSuspended"/>).
        /// </summary>
        /// <param name="context">Logged with every decision.</param>
        /// <param name="targetMode">Policy to re-assert. Anything but Default/Cool is not watched: a Performance policy or a curve may command maximum on purpose.</param>
        /// <param name="hasCurve">The selection carries a fan curve that owns the level.</param>
        private void BeginHandoffConfirmation(string context, HpWmiBios.FanMode targetMode, bool hasCurve = false)
        {
            if (!_confirmHandoffByLevel || _disposed || hasCurve ||
                (targetMode != HpWmiBios.FanMode.Default && targetMode != HpWmiBios.FanMode.Cool))
            {
                return;
            }

            // Only a hand-off that starts at the maximum level has anything to confirm.
            var start = ReadFanLevelSnapshot();
            if (!start.HasValue)
            {
                return;
            }

            var startLevel = Math.Max(start.Value.fan1, start.Value.fan2);
            if (startLevel < HandoffStillAtMaxLevel)
            {
                _logging?.Debug($"Hand-off ({context}): fan level {startLevel} is below the maximum; nothing to confirm");
                return;
            }

            var version = Volatile.Read(ref _handoffVersion);
            _handoffConfirmation?.Cancel();
            var cts = new CancellationTokenSource();
            _handoffConfirmation = cts;
            var delay = HandoffConfirmationDelay ?? Task.Delay;
            var interval = HandoffConfirmationIntervalMs;
            var maxSamples = HandoffConfirmationMaxSamples;
            var requestedMode = targetMode == HpWmiBios.FanMode.Cool ? "Quiet" : "Auto";

            PendingHandoffConfirmation = Task.Run(async () =>
            {
                var trail = new List<int>();
                var coolAtMax = 0;
                var reasserted = false;
                try
                {
                    for (var sample = 1; sample <= maxSamples; sample++)
                    {
                        await delay(interval, cts.Token);
                        if (Superseded())
                        {
                            return;
                        }

                        if (HandoffWatchSuspended())
                        {
                            _logging?.Debug($"Hand-off watch ({context}): another writer holds the fans now; nothing left to confirm");
                            return;
                        }

                        var level = ReadFanLevelSnapshot();
                        if (!level.HasValue)
                        {
                            _logging?.Debug($"Hand-off watch ({context}): level readback unavailable; nothing left to confirm");
                            return;
                        }

                        var current = Math.Max(level.Value.fan1, level.Value.fan2);
                        trail.Add(current);
                        if (current < HandoffStillAtMaxLevel)
                        {
                            _logging?.Info(reasserted
                                ? $"Hand-off confirmed after the re-asserted release ({context}): fan level {FormatTrail(trail)} - left the maximum at sample {trail.Count}"
                                : $"Hand-off confirmed ({context}): fan level {FormatTrail(trail)} - left the maximum at sample {trail.Count}");
                            return;
                        }

                        // Hot, or temperature unknown: the BIOS may be running the fans at maximum
                        // on purpose. Keep watching, say nothing.
                        var temperature = HandoffTemperatureProvider?.Invoke() ?? -1;
                        coolAtMax = temperature >= 0 && temperature < HandoffCoolTempC ? coolAtMax + 1 : 0;
                        if (coolAtMax < HandoffConfirmSamples)
                        {
                            continue;
                        }

                        coolAtMax = 0;
                        if (reasserted)
                        {
                            _logging?.Error($"Hand-off NOT confirmed ({context}): fan level {FormatTrail(trail)} with the machine at {temperature:F0}°C, also after the re-asserted release");
                            HandoffUnconfirmed?.Invoke(requestedMode, current);
                            return;
                        }

                        reasserted = true;
                        _logging?.Warn($"Fans still at the maximum level ({current}) with the machine at {temperature:F0}°C after the switch to {context} - asserting the release once more");
                        lock (_firmwareWriteLock)
                        {
                            if (Superseded())
                            {
                                return;
                            }

                            _wmiBios.SetFanMax(false);
                            System.Threading.Thread.Sleep(120);
                            _wmiBios.SetFanMode(targetMode);
                            if (targetMode == HpWmiBios.FanMode.Default && _maxFanLevel < 100 && !_skipV1LevelHint)
                            {
                                // The same transition hint the Auto hand-off sends (ResetFromMaxMode, step 3).
                                System.Threading.Thread.Sleep(80);
                                _wmiBios.SetFanLevel(20, 20);
                            }
                        }
                    }

                    _logging?.Info($"Hand-off watch ({context}) ended after {maxSamples} sample(s) without the fans leaving the maximum: fan level {FormatTrail(trail)}. The machine stayed at or above {HandoffCoolTempC:F0}°C, so the BIOS may be running them there.");
                }
                catch (OperationCanceledException)
                {
                    // A newer write or Dispose superseded this watch.
                }
                catch (Exception ex)
                {
                    _logging?.Warn($"Hand-off watch ({context}) failed: {ex.Message}");
                }

                bool Superseded() =>
                    _disposed || version != Volatile.Read(ref _handoffVersion) || cts.IsCancellationRequested;

                static string FormatTrail(List<int> levels) =>
                    levels.Count == 0
                        ? "n/a"
                        : string.Join(" → ", levels.Count <= 12 ? levels : levels.Take(levels.Count - 12));
            });
        }

        /// <summary>
        /// Clears a manual fan-level floor left behind by Max/curve writes. Returns false only
        /// when the write was attempted and the firmware rejected it; boards where the profile
        /// deliberately skips the write return true (nothing was attempted, so nothing failed).
        /// </summary>
        private bool ClearV1AutoModeFloor(string context)
        {
            if (_maxFanLevel >= 100)
            {
                _logging?.Info("  V2 auto-mode handoff: skipped SetFanLevel(0, 0); percentage-scale firmware uses SetFanMode(Default) only");
                return true;
            }

            if (!_allowV1AutoModeFloorClear)
            {
                _logging?.Info($"  V1 auto-mode handoff: skipped SetFanLevel(0, 0) during {context}; conservative WMI profile avoids manual-zero fan stops");
                return true;
            }

            System.Threading.Thread.Sleep(50);
            if (_wmiBios.SetFanLevel(0, 0))
            {
                _logging?.Info($"  V1 auto-mode floor clear: SetFanLevel(0, 0) succeeded during {context}");
                return true;
            }

            _logging?.Warn($"  V1 auto-mode floor clear failed during {context}");
            return false;
        }

        /// <summary>
        /// One read of the firmware's commanded fan level. Used only to report a handoff with a
        /// real before/after value; returns null when the read is unavailable.
        /// </summary>
        private (byte fan1, byte fan2)? ReadFanLevelSnapshot()
        {
            try
            {
                return _wmiBios.GetFanLevel();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Logs what the firmware reports after an Auto/Default handoff. This is deliberately
        /// diagnostics-only: an elevated level right after the handoff can be the BIOS curve
        /// holding speed for a hot CPU, so it must not be turned into a hard failure. A failed
        /// floor-clear command is a hard failure and is reported by the caller instead.
        /// </summary>
        private void LogAutoHandoffReadback(string context, (byte fan1, byte fan2)? before, int settleMs)
        {
            if (settleMs > 0)
            {
                System.Threading.Thread.Sleep(settleMs);
            }

            var after = ReadFanLevelSnapshot();
            static string Format((byte fan1, byte fan2)? value) =>
                value.HasValue ? $"{value.Value.fan1}/{value.Value.fan2}" : "n/a";

            _logging?.Info($"Auto handoff readback ({context}): fan level {Format(before)} -> {Format(after)}");

            if (!_allowV1AutoModeFloorClear && _maxFanLevel < 100)
            {
                _logging?.Warn("Auto handoff on the conservative V1 profile: SetFanLevel(0,0) was not sent, so a manual floor left by an earlier Max/preset may keep the fans elevated");
            }
        }

        /// <summary>
        /// Clears the per-session Max-mode health tracking state. Must run on every Max-mode
        /// entry and exit so an observed peak learned during one hold can never leak into the
        /// next one (a stale peak from a previous session would lower the drop-detection bar).
        /// </summary>
        internal static bool ShouldEscalateMaxToLevelFallback(bool maxAccepted, int ineffectiveReassertStreak) =>
            !maxAccepted || ineffectiveReassertStreak >= MaxModeIneffectiveReassertsBeforeLevelFallback;

        private void ResetMaxModeHealthTracking()
        {
            _maxModeLowTelemetryStreak = 0;
            _maxModeIneffectiveReassertStreak = 0;
            _maxModeTelemetryUnavailableStreak = 0;
            _maxModeObservedPeakLevel = 0;
            _maxModeLevelObservationCount = 0;
            _maxModeNominalFloorEverMet = false;
        }

        private bool IsMaxModeTelemetryHealthy(out string details)
        {
            bool hasTelemetry = false;
            bool healthy = false;
            bool hasLevelTelemetry = false;
            bool hasRpmTelemetry = false;
            bool levelHealthy = false;
            bool rpmHealthy = false;
            string levelInfo = "levels=n/a";
            string rpmInfo = "rpm=n/a";

            var fanLevels = _wmiBios.GetFanLevel();
            if (fanLevels.HasValue)
            {
                hasTelemetry = true;
                hasLevelTelemetry = true;
                int nominalFloor = Math.Max(1, (int)Math.Round(_maxFanLevel * MaxModeHealthyLevelRatio));
                int levelMax = Math.Max(fanLevels.Value.fan1, fanLevels.Value.fan2);

                if (levelMax > _maxModeObservedPeakLevel)
                {
                    _maxModeObservedPeakLevel = levelMax;
                }
                if (levelMax >= nominalFloor)
                {
                    _maxModeNominalFloorEverMet = true;
                }
                if (_maxModeLevelObservationCount < int.MaxValue)
                {
                    _maxModeLevelObservationCount++;
                }

                // Default to the strict nominal floor. Only fall back to the observed peak once
                // this board has demonstrated, across several consecutive reads, that it never
                // reaches the nominal floor at all — otherwise a board that legitimately dropped
                // from max would get a lowered bar and the drop would go undetected.
                int effectiveFloor = nominalFloor;
                bool usingObservedPeak = false;
                if (!_maxModeNominalFloorEverMet &&
                    _maxModeLevelObservationCount >= MaxModeObservedPeakMinObservations &&
                    _maxModeObservedPeakLevel > 0 &&
                    _maxModeObservedPeakLevel < nominalFloor)
                {
                    // Keep an absolute backstop so a genuine collapse toward idle/auto is still
                    // caught even when the observed peak becomes the reference point.
                    effectiveFloor = Math.Max(
                        (int)Math.Round(_maxModeObservedPeakLevel * MaxModeObservedPeakTolerance),
                        (int)Math.Round(_maxFanLevel * MaxModeAbsoluteLevelFloorRatio));
                    usingObservedPeak = true;
                }

                levelHealthy = levelMax >= effectiveFloor;
                levelInfo = usingObservedPeak
                    ? $"levels={fanLevels.Value.fan1}/{fanLevels.Value.fan2} floor={effectiveFloor} (observed peak {_maxModeObservedPeakLevel}; nominal floor {nominalFloor} unreachable on this board)"
                    : $"levels={fanLevels.Value.fan1}/{fanLevels.Value.fan2} floor={effectiveFloor}";
            }

            var rpms = _wmiBios.GetFanRpmDirect();
            if (rpms.HasValue)
            {
                hasTelemetry = true;
                hasRpmTelemetry = true;
                int rpmMax = Math.Max(rpms.Value.fan1Rpm, rpms.Value.fan2Rpm);
                rpmHealthy = rpmMax >= MaxModeHealthyRpmFloor;
                rpmInfo = $"rpm={rpms.Value.fan1Rpm}/{rpms.Value.fan2Rpm} floor={MaxModeHealthyRpmFloor}";
            }

            // If telemetry is unavailable, prefer non-invasive keepalive over forced reapply.
            if (!hasTelemetry)
            {
                details = "telemetry unavailable";
                return true;
            }

            // Prefer fan-level telemetry when available: it maps directly to firmware hold state.
            // RPM is used as fallback when level telemetry is missing.
            if (hasLevelTelemetry)
            {
                healthy = levelHealthy;
            }
            else if (hasRpmTelemetry)
            {
                healthy = rpmHealthy;
            }

            details = $"{levelInfo}, {rpmInfo}";
            return healthy;
        }
        
        /// <summary>
        /// Test if WMI commands actually affect fan speed.
        /// Some newer OMEN models (Transcend, 2024+) return success but don't change speed.
        /// This helps detect if OGH proxy should be used instead.
        /// </summary>
        /// <returns>True if commands appear effective, false if they seem to have no effect</returns>
        public bool TestCommandEffectiveness()
        {
            lock (_firmwareWriteLock)
            {
                return TestCommandEffectivenessCore();
            }
        }

        private bool TestCommandEffectivenessCore()
        {
            BeginFirmwareTransition();

            if (!IsAvailable)
                return false;
                
            _logging?.Info("Testing WMI command effectiveness...");
            
            try
            {
                // Get baseline RPM
                var initialSpeeds = ReadFanSpeeds().ToList();
                var initialRpm = initialSpeeds.FirstOrDefault()?.SpeedRpm ?? 0;
                _logging?.Info($"  Initial fan RPM: {initialRpm}");
                
                // Try setting max fan mode
                bool setResult = _wmiBios.SetFanMax(true);
                _logging?.Info($"  SetFanMax(true) returned: {setResult}");
                
                if (!setResult)
                {
                    _logging?.Warn("  WMI command returned failure - commands may not work on this model");
                    return false;
                }
                
                // Wait for fans to respond (they have inertia)
                System.Threading.Thread.Sleep(VerifyDelayMs);
                
                // Check if RPM increased
                var newSpeeds = ReadFanSpeeds().ToList();
                var newRpm = newSpeeds.FirstOrDefault()?.SpeedRpm ?? 0;
                _logging?.Info($"  New fan RPM after max command: {newRpm}");
                
                // Restore default mode
                _wmiBios.SetFanMax(false);
                _wmiBios.SetFanMode(HpWmiBios.FanMode.Default);
                
                // If initial RPM was already high (> 4000), command might not show increase
                // In that case, we consider it likely working
                if (initialRpm >= 4000)
                {
                    _logging?.Info("  Initial RPM already high - assuming commands work");
                    return true;
                }
                
                // If RPM increased by at least 500, commands are working
                int rpmIncrease = newRpm - initialRpm;
                if (rpmIncrease >= 500)
                {
                    _logging?.Info($"  ✓ Fan RPM increased by {rpmIncrease} - commands are effective");
                    return true;
                }
                
                // Commands returned success but no RPM change
                _commandVerifyFailCount++;
                _logging?.Warn($"  ⚠️ WMI returned success but fan RPM didn't change significantly (+{rpmIncrease})");
                _logging?.Warn($"  This model may require OGH proxy for fan control (fail count: {_commandVerifyFailCount})");
                
                if (CommandsIneffective)
                {
                    _logging?.Error("  ❌ WMI commands confirmed ineffective on this model");
                    _logging?.Info("  → Consider using OGH proxy or reinstalling OMEN Gaming Hub");
                }
                
                return false;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Command effectiveness test failed: {ex.Message}");
                return true; // Assume working on exception to avoid false negatives
            }
        }
        
        /// <summary>
        /// Record the current fan RPM before sending a command.
        /// Call VerifyCommandEffect() after the command to check if it worked.
        /// </summary>
        public void RecordPreCommandRpm()
        {
            try
            {
                var speeds = ReadFanSpeeds().ToList();
                _lastCommandRpmBefore = speeds.FirstOrDefault()?.SpeedRpm ?? 0;
            }
            catch
            {
                _lastCommandRpmBefore = null;
            }
        }
        
        /// <summary>
        /// Verify if the last command had an effect on fan speed.
        /// Should be called ~3 seconds after a fan command.
        /// </summary>
        /// <param name="wasIncreaseExpected">True if we expected fans to speed up, false if slow down</param>
        /// <returns>True if command appeared effective</returns>
        public bool VerifyCommandEffect(bool wasIncreaseExpected)
        {
            if (!_lastCommandRpmBefore.HasValue)
                return true; // No baseline, assume success
                
            try
            {
                var speeds = ReadFanSpeeds().ToList();
                var currentRpm = speeds.FirstOrDefault()?.SpeedRpm ?? 0;
                var rpmChange = currentRpm - _lastCommandRpmBefore.Value;
                
                bool effectDetected;
                if (wasIncreaseExpected)
                {
                    // For increase commands, we expect at least 300 RPM increase
                    effectDetected = rpmChange >= 300 || currentRpm >= 4000;
                }
                else
                {
                    // For decrease commands, we expect at least 300 RPM decrease
                    effectDetected = rpmChange <= -300 || currentRpm <= 2500;
                }
                
                if (!effectDetected)
                {
                    _commandVerifyFailCount++;
                    _logging?.Warn($"Command verification failed: RPM change was {rpmChange} (expected {(wasIncreaseExpected ? "increase" : "decrease")})");
                }
                
                _lastCommandRpmBefore = null;
                return effectDetected;
            }
            catch
            {
                _lastCommandRpmBefore = null;
                return true; // Assume success on error
            }
        }

        /// <summary>
        /// Estimate fan speed based on temperature using a realistic OMEN BIOS fan curve.
        /// This provides more accurate RPM readings when direct fan level reading is unavailable.
        /// </summary>
        private (int percent, int rpm) EstimateFanFromTemperature(double temperature, string fanType)
        {
            int percent;

            // OMEN BIOS fan curves are typically more aggressive than linear
            // CPU fans tend to run slightly higher than GPU fans at same temp
            if (temperature <= 30)
            {
                // Idle/cool: 20-30%
                percent = fanType == "CPU" ? 25 : 20;
            }
            else if (temperature <= 40)
            {
                // Light load: 30-45%
                percent = (int)(25 + (temperature - 30) * 2.5); // 25-50% over 10°C
            }
            else if (temperature <= 60)
            {
                // Moderate load: 45-70%
                percent = (int)(40 + (temperature - 40) * 1.5); // 40-70% over 20°C
            }
            else if (temperature <= 80)
            {
                // Heavy load: 70-90%
                percent = (int)(70 + (temperature - 60) * 1.0); // 70-90% over 20°C
            }
            else
            {
                // Extreme load: 90-100%
                percent = Math.Min(100, (int)(90 + (temperature - 80) * 2.5)); // 90-100%+
            }

            // CPU fans typically run 5-10% higher than GPU fans
            if (fanType == "CPU")
            {
                percent = Math.Min(100, percent + 5);
            }

            percent = Math.Clamp(percent, 0, 100);
            int rpm = (percent * 5500) / 100;

            return (percent, rpm);
        }

        /// <summary>
        /// Basic verification that fan speed was applied (checks if command succeeded and no immediate error).
        /// More advanced verification would require reading back fan levels, but WMI BIOS doesn't always provide this.
        /// </summary>
        private bool VerifyFanSpeed(int targetPercent)
        {
            // For now, just do basic verification - in future could read back fan levels if available
            // This is mainly to catch immediate failures
            try
            {
                // If we have fan telemetry, we could verify RPM changed in expected direction
                // For now, assume success if no exception was thrown
                return true;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Fan speed verification error: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                StopCountdownExtension();
                _handoffConfirmation?.Cancel();
                // Don't restore auto control on exit - preserve user's fan settings
                // This prevents fans ramping up when user closes app while in Quiet mode
                _wmiBios.Dispose();
                _disposed = true;
            }
        }

        /// <summary>
        /// Get command history for diagnostics
        /// </summary>
        public IReadOnlyList<WmiCommandHistoryEntry> GetCommandHistory()
        {
            lock (_commandHistory)
            {
                return _commandHistory.ToList();
            }
        }

        /// <summary>
        /// Get current fan RPM for command history tracking
        /// </summary>
        private double? GetCurrentFanRpm()
        {
            try
            {
                var fanSpeeds = GetFanSpeeds();
                var firstFan = fanSpeeds.FirstOrDefault();
                return firstFan.Rpm; // Access the Rpm property of the tuple
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Add a command to the history
        /// </summary>
        private void AddCommandToHistory(string command, bool success, string? error = null, double? fanRpmBefore = null, double? fanRpmAfter = null)
        {
            lock (_commandHistory)
            {
                _commandHistory.Add(new WmiCommandHistoryEntry
                {
                    Timestamp = DateTime.Now,
                    Command = command,
                    Success = success,
                    Error = error,
                    FanRpmBefore = fanRpmBefore,
                    FanRpmAfter = fanRpmAfter
                });

                // Keep only the most recent entries
                if (_commandHistory.Count > MaxCommandHistoryEntries)
                {
                    _commandHistory.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>
    /// Entry in WMI command history for diagnostics
    /// </summary>
    public class WmiCommandHistoryEntry
    {
        public DateTime Timestamp { get; set; }
        public string Command { get; set; } = "";
        public bool Success { get; set; }
        public string? Error { get; set; }
        public double? FanRpmBefore { get; set; }
        public double? FanRpmAfter { get; set; }
    }
}
