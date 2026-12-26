using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using System.Threading;
using System.Threading.Tasks;
using OmenCore.Models;
using OmenCore.Services;

namespace OmenCore.Hardware
{
    /// <summary>
    /// Self-sustaining WMI BIOS + NVAPI hardware monitor - no external monitoring dependency.
    ///
    /// This is OmenCore's PRIMARY monitoring bridge. It reads all sensor data using
    /// native Windows APIs and NVIDIA's NVAPI - no external kernel drivers required.
    ///
    /// Data Sources:
    /// - CPU/GPU Temperature: HP WMI BIOS (command 0x23) - same as OmenMon
    /// - Fan RPM: HP WMI BIOS (command 0x38) - hardware-accurate
    /// - CPU Load: Windows PerformanceCounter
    /// - GPU Load/Temp/Clocks/VRAM/Power: NVAPI (via NvAPIWrapper)
    /// - CPU Throttling: PawnIO MSR 0x19C (if available)
    /// - RAM: WMI Win32_OperatingSystem / Win32_ComputerSystem
    /// - Battery: WMI Win32_Battery + SystemInformation.PowerStatus
    /// - SSD Temperature: WMI MSStorageDriver (if available)
    ///
    /// PawnIO is used ONLY for MSR-based throttling detection - NOT for core monitoring.
    /// </summary>
    public class WmiBiosMonitor : IHardwareMonitorBridge, IAdaptiveSamplingBridge, ICpuTemperatureSourceComparer, IDisposable
    {
        private readonly LoggingService? _logging;
        private readonly HpWmiBios _wmiBios;
        private readonly NvapiService? _nvapi;
        private readonly PawnIOMsrAccess? _msrAccess;
        private readonly string _systemModel;
        private readonly bool _preferWorkerCpuTempForModel;
        private readonly bool _workerBackedCpuTempOverrideEnabled;
        private bool _disposed;

        // Cached values for performance
        private double _cachedCpuTemp;
        private double _cachedGpuTemp;
        private int _cachedCpuFanRpm;
        private int _cachedGpuFanRpm;
        private RpmSource _cachedFanRpmSource = RpmSource.Unknown;
        private DateTime _lastUpdate = DateTime.MinValue;
        private readonly TimeSpan _cacheLifetime = TimeSpan.FromMilliseconds(500);
        private readonly SemaphoreSlim _updateGate = new(1, 1);

        // CPU/GPU load
        private double _cachedCpuLoad;
        private double _cachedGpuLoad;
        
        // CPU clock from WMI
        private double _cachedCpuClockMhz;
        
        // ACPI thermal zone for higher-precision CPU temp
        private bool _acpiThermalAvailable = true; // Try ACPI first, disable on failure
        private string? _cpuThermalZoneInstance;
        private string? _lastLoggedAcpiZoneInstance;
        
        // CPU temperature freeze detection (AMD WMI BIOS sensor sometimes stops updating)
        private double _lastCpuTempReading;
        private int _consecutiveIdenticalCpuTempReads;
        // ACPI thermal zone freeze detection (for non-HP devices where WMI BIOS is unavailable)
        private double _lastAcpiCpuTempReading;
        private int _consecutiveIdenticalAcpiTempReads;
        private double _lastValidCpuTempBeforeFreeze;
        private const int MaxConsecutiveIdenticalTempReads = 20;
        private const int IdleConsecutiveIdenticalTempReads = 40;
        private const int FreezeWarnCooldownSeconds = 60;

        // Freeze detection must account for sensor quantization. HP WMI BIOS reports temperature in
        // whole degrees Celsius, so a machine sitting at thermal equilibrium legitimately reports the
        // SAME integer for many consecutive reads — that is a working sensor, not a stuck one.
        //
        // Counting identical reads alone produced heavy false positives in the field: a diagnostics
        // bundle for board 8A18 (GitHub #152/#153) contained 48 "appears frozen" warnings in a single
        // session, including a GPU pinned at 100% load holding a steady 48°C. Users reasonably read
        // that as "temps are broken" and filed it as a bug.
        //
        // A stable temperature is only genuinely suspicious when a correlated signal says it should
        // have moved. Load is the cheapest such signal already sampled here: if load swung materially
        // while the temperature did not budge by even one quantization step, the sensor really does
        // look wedged. If load was also flat, steady temperature is the expected outcome and no
        // warning is warranted. An absolute read-count ceiling still catches a sensor wedged through
        // a long stretch of genuinely constant load.
        private const double FreezeLoadVarianceThresholdPercent = 15.0;
        private const int AbsoluteFreezeReadCeiling = 150;
        private double _cpuLoadMinDuringIdenticalTemp = double.MaxValue;
        private double _cpuLoadMaxDuringIdenticalTemp = double.MinValue;
        private double _gpuLoadMinDuringIdenticalTemp = double.MaxValue;
        private double _gpuLoadMaxDuringIdenticalTemp = double.MinValue;
        // Tracked separately from the WMI CPU range above: the ACPI path has its own identical-read
        // counter, so sharing one range would let an ACPI temp change reset the window while the WMI
        // counter was still accumulating (masking a real WMI-side freeze).
        private double _acpiLoadMinDuringIdenticalTemp = double.MaxValue;
        private double _acpiLoadMaxDuringIdenticalTemp = double.MinValue;
        private bool _cpuTempFrozen;
        private DateTime _cpuTempFrozeAt = DateTime.MinValue;
        private DateTime _lastCpuFreezeWarnAt = DateTime.MinValue;
        private bool _cpuTempFallbackLogged;
        private bool _modelCpuTempPreferenceLogged;
        private LibreHardwareMonitorImpl? _tempFallbackMonitor;
        private bool _tempFallbackInitAttempted;
        private bool _lhmFallbackDisabledLogged;
        private const double ImplausiblyLowCpuTempThresholdC = 45.0;
        private const double CpuLoadThresholdForLowTempFallbackPercent = 20.0;
        private const double CpuPowerThresholdForLowTempFallbackWatts = 20.0;
        private const double CpuAuthorityMismatchDeltaThresholdC = 12.0;
        private const double CpuAuthorityMismatchFallbackMinTempC = 55.0;
        private const double CpuLoadThresholdForAuthorityMismatchPercent = 12.0;
        private const double CpuPowerThresholdForAuthorityMismatchWatts = 12.0;
        private const int CpuAuthorityMismatchConfirmReadings = 2;
        private const int CpuFallbackHoldSeconds = 120;
        private const double MaxAcpiDeltaFromWmiC = 18.0;
        // #282: the worker client waits up to WorkerSampleWaitMs for a fresh sample and then returns its cached one.
        // An outer budget equal to that wait always expired first, so a slow worker tripped the 30 s cooldown and the
        // frozen ACPI value stayed on screen. The margin lets the inner wait finish and hand back the cached sample.
        internal const int CpuFallbackReadTimeoutMs = HardwareWorkerClient.RequestTimeoutMs + 200; // Wait past the 2000ms IPC pipe timeout before disabling fallback
        private const int CpuFallbackReadBaseCooldownSeconds = 30;
        private const int CpuFallbackReadCooldownSeconds = CpuFallbackReadBaseCooldownSeconds;
        private const int CpuFallbackReadMaxCooldownSeconds = 300;
        private const int WorkerCpuTempLastGoodGraceSeconds = 300;
        private DateTime _cpuFallbackHoldUntilUtc = DateTime.MinValue;
        private DateTime _cpuFallbackReadDisabledUntilUtc = DateTime.MinValue;
        private bool _cpuFallbackTimeoutLogged;
        private bool _workerCpuTempReuseLogged;
        private double _lastWorkerCpuTempReading;
        private DateTime _lastWorkerCpuTempReadingUtc = DateTime.MinValue;
        private int _cpuFallbackTimeoutStreak;
        private int _cpuAuthorityMismatchConsecutiveReadings;
        private string _cpuTemperatureAuthoritySource = "WMI BIOS";
        private string _cpuTemperatureAuthorityReason = "Startup default";
        private DateTime _cpuTemperatureAuthorityLastSwitchUtc = DateTime.MinValue;
        private DateTime _cpuTemperatureAuthorityLastWarnUtc = DateTime.MinValue;
        private int _cpuTemperatureAuthoritySwitchCount;
        private const int CpuAuthoritySwitchWarnCooldownSeconds = 30;

        // Symmetric debounce for CPU-temperature-authority transitions. Previously only the
        // "returning to WMI BIOS" direction required confirmed consecutive readings
        // (CpuPrimaryAuthorityRecoveryConfirmReadings) - switching to ACPI Thermal Zone or into
        // LHM Fallback happened instantly on a single reading. Real field logs showed one
        // session with ~192 authority switches, the large majority ACPI<->Fallback flip-flops,
        // because a single 1C cross-sensor difference was enough to switch immediately in that
        // direction. This generalizes the existing WMI-only debounce to every noise-driven
        // transition. Deliberate transitions (a model-specific override, or a hard read
        // timeout with no alternative) intentionally bypass this and call
        // SetCpuTemperatureAuthority directly - see call sites.
        private string? _pendingCpuAuthoritySource;
        private int _pendingCpuAuthorityConfirmCount;
        private const int CpuAuthoritySwitchConfirmReadings = 3;

        /// <summary>
        /// Requests a CPU-temperature-authority transition through the debounce above.
        /// </summary>
        private void RequestCpuTemperatureAuthority(string source, string reason)
        {
            if (string.Equals(_cpuTemperatureAuthoritySource, source, StringComparison.Ordinal))
            {
                // Already active - refresh the reason text (e.g. updated readings) without
                // needing to re-confirm a switch that already happened.
                SetCpuTemperatureAuthority(source, reason);
                _pendingCpuAuthoritySource = null;
                _pendingCpuAuthorityConfirmCount = 0;
                return;
            }

            if (string.Equals(_pendingCpuAuthoritySource, source, StringComparison.Ordinal))
            {
                _pendingCpuAuthorityConfirmCount++;
            }
            else
            {
                _pendingCpuAuthoritySource = source;
                _pendingCpuAuthorityConfirmCount = 1;
            }

            if (_pendingCpuAuthorityConfirmCount >= CpuAuthoritySwitchConfirmReadings)
            {
                SetCpuTemperatureAuthority(source, reason);
                _pendingCpuAuthoritySource = null;
                _pendingCpuAuthorityConfirmCount = 0;
            }
        }

        /// <summary>
        /// Clears any in-progress authority-switch confirmation toward the given source(s) -
        /// called when an intervening tick proposes a different direction entirely, so
        /// non-consecutive proposals can't silently satisfy the confirm count.
        /// </summary>
        private void ResetPendingCpuAuthorityIfMatches(params string[] sources)
        {
            if (_pendingCpuAuthoritySource != null && Array.IndexOf(sources, _pendingCpuAuthoritySource) >= 0)
            {
                _pendingCpuAuthoritySource = null;
                _pendingCpuAuthorityConfirmCount = 0;
            }
        }
        
        // GPU temperature freeze detection (similar to CPU temp)
        private double _lastGpuTempReading;
        private int _consecutiveIdenticalGpuTempReads;
        private double _lastValidGpuTempBeforeFreeze;
        private bool _gpuTempFrozen;
        private bool _workerGpuTempLogged;
        private DateTime _gpuTempFrozeAt = DateTime.MinValue;
        private DateTime _lastGpuFreezeWarnAt = DateTime.MinValue;
        private int _consecutiveGpuInactiveReads;
        private bool _gpuInactive;
        // Set from the dGPU's actual PnP power state rather than inferred from telemetry.
        private bool _gpuAsleepFromProbe;
        private int _updateReadingsCount;
        
        // GPU metrics from NVAPI
        private double _cachedGpuPowerWatts;
        private double _lastValidGpuPowerWatts;
        private int _consecutiveZeroGpuPowerReads;
        private double _cachedGpuClockMhz;
        private double _cachedGpuMemClockMhz;
        private double _cachedGpuVramUsedMb;
        private double _cachedGpuVramTotalMb;
        private string _cachedGpuName = string.Empty;
        
        // CPU throttling & power from PawnIO MSR
        private bool _cachedCpuThermalThrottling;
        private bool _cachedCpuPowerThrottling;
        private double _cachedCpuPowerWatts;
        private double _lastValidCpuPowerWatts;
        private int _consecutiveZeroCpuPowerReads;

        // Power telemetry smoothing for transient sensor dropouts
        private const int MaxTransientZeroPowerReads = 30;
        private const double ActiveLoadThresholdPercent = 2.0;
        private const double ActiveTempThresholdC = 38.0;
        private bool _powerFallbackLogged;

        // Windows GPU engine counters fallback (self-reliant, no worker dependency)
        // One category read per poll instead of one PerformanceCounter per engine instance (see GpuEngineLoadSampler).
        private readonly GpuEngineLoadSampler _gpuEngineLoad = new();
        private bool _gpuEngineFallbackLogged;
        private string _gpuLoadSource = "NVAPI";
        
        // SSD temperature — queried via a separate root\Microsoft\Windows\Storage WMI namespace
        // connection, which is more expensive than a same-namespace query. The value changes
        // slowly, so it does not need to be re-queried on every monitoring tick (previously was).
        private double _cachedSsdTemp;
        private bool _ssdTempAvailable = true; // Optimistic, disable on first failure
        private DateTime _lastSsdTempQueryUtc = DateTime.MinValue;
        private static readonly TimeSpan SsdTempQueryInterval = TimeSpan.FromSeconds(5);

        // CPU clock speed (Win32_Processor) is telemetry/display-only (not used by any control
        // or safety decision); throttling its WMI query reduces redundant polling pressure
        // without any user-visible change at typical monitoring cadence.
        private DateTime _lastCpuClockQueryUtc = DateTime.MinValue;
        private static readonly TimeSpan CpuClockQueryInterval = TimeSpan.FromSeconds(2);
        
        // Battery
        private double _cachedBatteryDischargeRate;
        private double _cachedBatteryChargePercent = -1;
        private bool _batteryMonitoringDisabled;
        private bool _batteryDischargeRateSupported = true;
        private int _consecutiveZeroBatteryReads;
        private const int MaxZeroBatteryReadsBeforeDisable = 3;
        private DateTime _lastBatteryQuery = DateTime.MinValue;
        private readonly TimeSpan _batteryQueryCooldown = TimeSpan.FromSeconds(10);
        private DateTime _lastBatteryDischargeRateWarnAt = DateTime.MinValue;
        private int _suppressedBatteryDischargeRateWarnCount;
        private static readonly TimeSpan BatteryDischargeRateWarnInterval = TimeSpan.FromMinutes(2);
        
        // NVAPI failure tracking — disable after repeated failures, then auto-recover after cooldown
        private int _nvapiConsecutiveFailures;
        private bool _nvapiMonitoringDisabled;
        private DateTime _nvapiDisabledUntil = DateTime.MinValue;
        private int _nvapiCallInFlight;
        private const int MaxNvapiFailuresBeforeDisable = 10;
        private const int NvapiRecoveryCooldownSeconds = 60;
        
        // MSI Afterburner coexistence — read GPU metrics from shared memory instead of NVAPI polling
        private ConflictDetectionService? _afterburnerService;
        private bool _afterburnerCoexistenceActive;
        private volatile bool _staticTraySamplingMode;
        private DateTime _lastExpensiveGpuTelemetryUtc = DateTime.MinValue;
        private static readonly TimeSpan StaticTrayGpuTelemetryInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan BatteryGpuTelemetryInterval = TimeSpan.FromSeconds(10);
        private bool _batteryGpuTelemetryThrottledLogged;
        // #177: when NVAPI last gave a die temperature, and the refresh interval in force then.
        private DateTime _lastNvapiGpuTempUtc = DateTime.MinValue;
        private TimeSpan _currentExpensiveGpuInterval = TimeSpan.Zero;

        // CPU PerformanceCounter — persistent instance avoids 100ms sleep + allocation every poll
        private System.Diagnostics.PerformanceCounter? _cpuPerfCounter;
        private bool _cpuPerfCounterAvailable = true;
        private static int _workerPrelaunchAttempted;
        private static Process? _prelaunchedWorkerProcess;
        private static readonly object _workerPrelaunchLock = new();
        
        public bool IsAvailable => _wmiBios.IsAvailable;

        /// <summary>
        /// True when model-specific CPU temperature source override is active.
        /// </summary>
        public bool IsModelCpuTempOverrideActive => _preferWorkerCpuTempForModel;

        /// <summary>
        /// Human-readable model name used for CPU temperature source override decisions.
        /// </summary>
        public string ModelName => _systemModel;

        public string MonitoringSource
        {
            get
            {
                var baseSource = _nvapi?.IsAvailable == true
                    ? "WMI BIOS + NVAPI (Self-Sustaining)"
                    : "WMI BIOS (Self-Sustaining)";
                return $"{baseSource} | CPU Authority: {_cpuTemperatureAuthoritySource}";
            }
        }

        public string CpuTemperatureAuthoritySource => _cpuTemperatureAuthoritySource;

        public string CpuTemperatureAuthorityReason => _cpuTemperatureAuthorityReason;

        public DateTime CpuTemperatureAuthorityLastSwitchUtc => _cpuTemperatureAuthorityLastSwitchUtc;

        public int CpuTemperatureAuthoritySwitchCount => _cpuTemperatureAuthoritySwitchCount;
        
        /// <summary>
        /// Creates a self-sustaining hardware monitor.
        /// </summary>
        /// <param name="logging">Logging service</param>
        /// <param name="nvapi">Optional NVAPI service for GPU metrics (load, clocks, VRAM, power)</param>
        /// <param name="msrAccess">Optional PawnIO MSR access for CPU throttling detection</param>
        public WmiBiosMonitor(LoggingService? logging = null, NvapiService? nvapi = null, PawnIOMsrAccess? msrAccess = null)
        {
            _logging = logging;
            _wmiBios = new HpWmiBios(logging);
            _nvapi = nvapi;
            _msrAccess = msrAccess;
            _systemModel = GetSystemModel();
            _preferWorkerCpuTempForModel = ShouldPreferWorkerCpuTemp(_systemModel);
            // For models where WMI BIOS reports coarse/slow-updating CPU temps (e.g. 17-ck2xxx),
            // always use the LHM-backed temp source — either via the worker process when available,
            // or in-process LibreHardwareMonitor when the worker isn't found.
            // Without this, WMI BIOS integer temps (e.g. stuck at 44°C idle) never update accurately
            // and fan curves make decisions on stale data.
            _workerBackedCpuTempOverrideEnabled = _preferWorkerCpuTempForModel;
            
            if (_wmiBios.IsAvailable)
            {
                _logging?.Info("[WmiBiosMonitor] ✓ HP WMI BIOS available — primary temp/fan source");
            }
            else
            {
                _logging?.Warn("[WmiBiosMonitor] ✗ WMI BIOS not available — monitoring will be limited");
            }
            
            if (_nvapi?.IsAvailable == true)
            {
                _cachedGpuName = _nvapi.GpuName;
                _logging?.Info($"[WmiBiosMonitor] ✓ NVAPI available — GPU metrics: {_cachedGpuName}");
            }
            else
            {
                _logging?.Info("[WmiBiosMonitor] NVAPI not available — GPU load/clocks/VRAM will be unavailable");
            }
            
            if (_msrAccess != null)
            {
                _logging?.Info("[WmiBiosMonitor] ✓ PawnIO MSR available — CPU throttling detection enabled");
            }

            if (_workerBackedCpuTempOverrideEnabled)
            {
                var workerFound = !string.IsNullOrEmpty(ResolveWorkerExecutablePath());
                if (workerFound)
                    _logging?.Warn($"[WmiBiosMonitor] Model '{_systemModel}' detected — prioritizing worker-backed LHM CPU temperature for accuracy");
                else
                    _logging?.Warn($"[WmiBiosMonitor] Model '{_systemModel}' detected — worker not found; using in-process LHM CPU temperature (WMI BIOS reads coarse on this model)");
            }

            TryPrelaunchHardwareWorker();

            // Prewarm the fallback monitor so the crash-isolated hardware worker is available
            // shortly after app startup rather than only on first fallback event.
            _ = EnsureTempFallbackMonitor();

            // Initialise the CPU PerformanceCounter on a background thread — the constructor +
            // first NextValue() call can block the calling thread for 8-10 seconds on some machines.
            // The read path already guards with (_cpuPerfCounterAvailable && _cpuPerfCounter != null)
            // so missing the first few poll cycles is harmless.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var pc = new System.Diagnostics.PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                    pc.NextValue(); // baseline — must be called before first real read
                    _cpuPerfCounter = pc; // assign after warm-up so read path never sees a cold counter
                    _logging?.Info("[WmiBiosMonitor] ✓ CPU PerformanceCounter initialised (persistent, background)");
                }
                catch (Exception ex)
                {
                    _cpuPerfCounterAvailable = false;
                    _logging?.Warn($"[WmiBiosMonitor] CPU PerformanceCounter not available: {ex.Message}");
                }
            });
        }
        
        /// <summary>
        /// Enable Afterburner coexistence mode. When Afterburner shared memory is available,
        /// GPU temp/clocks/power are read from it instead of NVAPI, eliminating polling contention.
        /// NVAPI is reduced to load+VRAM only (lightweight calls with minimal contention).
        /// </summary>
        public void SetAfterburnerCoexistence(ConflictDetectionService conflictService)
        {
            _afterburnerService = conflictService;
            _logging?.Info("[WmiBiosMonitor] Afterburner coexistence configured — will auto-activate when shared memory is available");
        }

        public void SetStaticTraySamplingMode(bool enabled)
        {
            if (_staticTraySamplingMode == enabled)
            {
                return;
            }

            _staticTraySamplingMode = enabled;
            if (!enabled)
            {
                _lastExpensiveGpuTelemetryUtc = DateTime.MinValue;
            }

            _logging?.Info(enabled
                ? "[WmiBiosMonitor] Static tray sampling enabled — expensive GPU telemetry refresh reduced"
                : "[WmiBiosMonitor] Static tray sampling disabled — full GPU telemetry cadence restored");
        }
        
        public async Task<MonitoringSample> ReadSampleAsync(CancellationToken token)
        {
            // Check cache
            if (DateTime.Now - _lastUpdate < _cacheLifetime)
            {
                return BuildSampleFromCache();
            }

            if (_disposed) return BuildSampleFromCache();
            await _updateGate.WaitAsync(token);
            try
            {
                // Re-check cache after waiting for in-flight update
                if (DateTime.Now - _lastUpdate < _cacheLifetime)
                {
                    return BuildSampleFromCache();
                }

                await Task.Run(() => UpdateReadings(), token);
                _lastUpdate = DateTime.Now;
            }
            finally
            {
                // Guard against ObjectDisposedException if WmiBiosMonitor is disposed
                // while a monitoring iteration is in flight (shutdown race condition).
                try { _updateGate.Release(); }
                catch (ObjectDisposedException) { }
            }
            
            return BuildSampleFromCache();
        }
        
        /// <summary>
        /// Reset accumulated failure state so the next poll cycle retries all sources.
        /// Called by HardwareMonitoringService after consecutive timeout errors, and also
        /// by RecoverAfterResumeAsync after the system wakes from sleep.
        /// </summary>
        public Task<bool> TryRestartAsync()
        {
            // Reset NVAPI suspended state so the next UpdateReadings() immediately retries
            // GPU telemetry rather than waiting for the cooldown timer to expire.
            if (Volatile.Read(ref _nvapiCallInFlight) != 0)
            {
                _nvapiMonitoringDisabled = true;
                _nvapiDisabledUntil = DateTime.Now.AddSeconds(NvapiRecoveryCooldownSeconds);
                _logging?.Warn($"[WmiBiosMonitor] TryRestartAsync: previous NVAPI call is still wedged in-flight — suspending NVAPI for {NvapiRecoveryCooldownSeconds}s to avoid driver TDR");
            }
            else if (_nvapiMonitoringDisabled)
            {
                _nvapiMonitoringDisabled = false;
                _nvapiConsecutiveFailures = 0;
                _nvapiDisabledUntil = DateTime.MinValue;
                _logging?.Info("[WmiBiosMonitor] TryRestartAsync: NVAPI failure state cleared — GPU monitoring will retry on next poll");
            }
            else
            {
                _logging?.Info("[WmiBiosMonitor] TryRestartAsync: NVAPI monitoring active — no NVAPI state to reset");
            }

            // After sleep/wake, the hardware worker process may have exited (Windows can kill
            // background processes during sleep, or the orphan-timeout fires before the system
            // resumes). The cached _tempFallbackMonitor still holds a reference to the dead
            // worker's IPC channel, so GetCpuTemperature() returns the last stale value
            // (e.g. 44°C frozen) instead of live data. Disposing and nulling the monitor
            // forces EnsureTempFallbackMonitor() to create a fresh instance that connects
            // to the newly-started worker on the next poll cycle.
            if (_tempFallbackMonitor != null)
            {
                try { _tempFallbackMonitor.Dispose(); }
                catch (Exception ex)
                {
                    _logging?.Debug($"[WmiBiosMonitor] Temp fallback dispose during restart failed: {ex.Message}");
                }
                _tempFallbackMonitor = null;
                _tempFallbackInitAttempted = false;
                _modelCpuTempPreferenceLogged = false;
                _cpuTempFallbackLogged = false;
                _logging?.Info("[WmiBiosMonitor] TryRestartAsync: worker-backed temp monitor reset — will reconnect on next poll");
            }

            // Allow TryPrelaunchHardwareWorker() to run again so the worker process is
            // restarted if it died during sleep. Interlocked reset lets the guard pass once.
            Interlocked.Exchange(ref _workerPrelaunchAttempted, 0);
            TryPrelaunchHardwareWorker();

            return Task.FromResult(true);
        }
        
        /// <summary>
        /// Records the load observed while a temperature reading has been holding the same value, so
        /// freeze detection can tell "sensor wedged" apart from "thermal equilibrium".
        /// </summary>
        private static void TrackLoadRangeDuringIdenticalTemp(double load, ref double min, ref double max)
        {
            if (load < min) min = load;
            if (load > max) max = load;
        }

        private static void ResetLoadRangeDuringIdenticalTemp(ref double min, ref double max)
        {
            min = double.MaxValue;
            max = double.MinValue;
        }

        private static double LoadSwing(double min, double max)
        {
            if (min > max)
            {
                return 0; // no observations recorded yet
            }

            return max - min;
        }

        /// <summary>
        /// Decides whether a run of identical temperature readings is genuinely suspicious.
        /// </summary>
        /// <remarks>
        /// HP WMI BIOS temperature is quantized to whole degrees, so an identical value repeating is
        /// the expected result at thermal equilibrium — it is only evidence of a stuck sensor if load
        /// moved materially over the same window and the temperature still did not shift by even one
        /// quantization step. <see cref="AbsoluteFreezeReadCeiling"/> remains a backstop so a sensor
        /// wedged through a long stretch of genuinely constant load is still reported.
        /// </remarks>
        private static bool IsIdenticalTempSuspicious(int consecutiveIdenticalReads, double loadMin, double loadMax)
        {
            if (consecutiveIdenticalReads >= AbsoluteFreezeReadCeiling)
            {
                return true;
            }

            return LoadSwing(loadMin, loadMax) >= FreezeLoadVarianceThresholdPercent;
        }

        private readonly SensorAliasTracker _biosTempAlias = new();

        private void UpdateReadings()
        {
            if (_disposed) return;
            
            try
            {
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 1: HP WMI BIOS — CPU/GPU temp + Fan RPM
                // This is the same source OmenMon uses. Rock-solid, no dependencies.
                // Only attempt when WMI BIOS is functional.
                // ═══════════════════════════════════════════════════════════════
                
                string? primaryCpuAuthoritySource = null;
                string? primaryCpuAuthorityReason = null;

                if (_wmiBios.IsAvailable)
                {
                    var temps = _wmiBios.GetBothTemperatures();
                    if (temps.HasValue)
                    {
                        var (cpuTemp, gpuTemp) = temps.Value;
                        if (_biosTempAlias.Observe(cpuTemp, gpuTemp))
                        {
                            _logging?.Warn($"BIOS temperature: CPU and GPU have returned the same value ({cpuTemp:F1}°C) for {SensorAliasTracker.ReportAfterReads} reads in a row. " +
                                           "On this board one thermal zone may answer both indices, so the two readings may not be independent (#157).");
                        }
                        var cpuFreezeThreshold = (_cachedCpuLoad < 20 && _cachedCpuPowerWatts <= 15)
                            ? IdleConsecutiveIdenticalTempReads
                            : MaxConsecutiveIdenticalTempReads;
                        var gpuFreezeThreshold = _cachedGpuLoad < 10
                            ? IdleConsecutiveIdenticalTempReads
                            : MaxConsecutiveIdenticalTempReads;

                        if (cpuTemp > 0)
                        {
                            // Detect CPU temperature freeze (AMD WMI sensor sometimes stops updating)
                            if (Math.Abs(cpuTemp - _lastCpuTempReading) < 0.1) // Same temp (within 0.1°C)
                            {
                                _consecutiveIdenticalCpuTempReads++;
                                TrackLoadRangeDuringIdenticalTemp(
                                    _cachedCpuLoad,
                                    ref _cpuLoadMinDuringIdenticalTemp,
                                    ref _cpuLoadMaxDuringIdenticalTemp);

                                if (_consecutiveIdenticalCpuTempReads > cpuFreezeThreshold &&
                                    !_cpuTempFrozen &&
                                    IsIdenticalTempSuspicious(
                                        _consecutiveIdenticalCpuTempReads,
                                        _cpuLoadMinDuringIdenticalTemp,
                                        _cpuLoadMaxDuringIdenticalTemp))
                                {
                                    var nowUtc = DateTime.UtcNow;
                                    if ((nowUtc - _lastCpuFreezeWarnAt).TotalSeconds >= FreezeWarnCooldownSeconds)
                                    {
                                        _cpuTempFrozen = true;
                                        _cpuTempFrozeAt = nowUtc;
                                        _lastCpuFreezeWarnAt = nowUtc;
                                        _logging?.Warn($"🥶 CPU temperature appears frozen at {cpuTemp:F1}°C for {_consecutiveIdenticalCpuTempReads} readings (load={_cachedCpuLoad:F0}%, power={_cachedCpuPowerWatts:F1}W, load swing during hold={LoadSwing(_cpuLoadMinDuringIdenticalTemp, _cpuLoadMaxDuringIdenticalTemp):F0}%)");
                                    }
                                }
                            }
                            else
                            {
                                // Temperature changed — sensor is responding
                                _consecutiveIdenticalCpuTempReads = 0;
                                ResetLoadRangeDuringIdenticalTemp(
                                    ref _cpuLoadMinDuringIdenticalTemp,
                                    ref _cpuLoadMaxDuringIdenticalTemp);
                                if (_cpuTempFrozen)
                                {
                                    TimeSpan frozenDuration = DateTime.UtcNow - _cpuTempFrozeAt;
                                    _logging?.Info($"✓ CPU temperature sensor recovered after {frozenDuration.TotalSeconds:F0}s freeze");
                                    _cpuTempFrozen = false;
                                }
                                _lastValidCpuTempBeforeFreeze = cpuTemp;
                            }

                            _lastCpuTempReading = cpuTemp;
                            _cachedCpuTemp = cpuTemp;
                            primaryCpuAuthoritySource = "WMI BIOS";
                            primaryCpuAuthorityReason = "Primary WMI CPU temperature accepted";
                        }
                        if (gpuTemp > 0)
                        {
                            bool nvapiTempFresh = NvapiGpuTempIsFresh(_lastNvapiGpuTempUtc, DateTime.UtcNow, _currentExpensiveGpuInterval);

                            // Only run WMI GPU freeze detection when WMI is actually the active GPU temperature source.
                            // When NVAPI is fresh (e.g. dGPU in D0 on HDMI), WMI often holds a flat ~41°C board-zone value.
                            if (!nvapiTempFresh && Math.Abs(gpuTemp - _lastGpuTempReading) < 0.1)
                            {
                                _consecutiveIdenticalGpuTempReads++;
                                TrackLoadRangeDuringIdenticalTemp(
                                    _cachedGpuLoad,
                                    ref _gpuLoadMinDuringIdenticalTemp,
                                    ref _gpuLoadMaxDuringIdenticalTemp);

                                if (_consecutiveIdenticalGpuTempReads > gpuFreezeThreshold &&
                                    !_gpuTempFrozen &&
                                    IsIdenticalTempSuspicious(
                                        _consecutiveIdenticalGpuTempReads,
                                        _gpuLoadMinDuringIdenticalTemp,
                                        _gpuLoadMaxDuringIdenticalTemp))
                                {
                                    var nowUtc = DateTime.UtcNow;
                                    if ((nowUtc - _lastGpuFreezeWarnAt).TotalSeconds >= FreezeWarnCooldownSeconds)
                                    {
                                        _gpuTempFrozen = true;
                                        _gpuTempFrozeAt = nowUtc;
                                        _lastGpuFreezeWarnAt = nowUtc;
                                        _logging?.Warn($"🥶 GPU temperature appears frozen at {gpuTemp:F1}°C for {_consecutiveIdenticalGpuTempReads} readings (load={_cachedGpuLoad:F0}%, load swing during hold={LoadSwing(_gpuLoadMinDuringIdenticalTemp, _gpuLoadMaxDuringIdenticalTemp):F0}%)");
                                    }
                                }
                            }
                            else
                            {
                                _consecutiveIdenticalGpuTempReads = 0;
                                ResetLoadRangeDuringIdenticalTemp(
                                    ref _gpuLoadMinDuringIdenticalTemp,
                                    ref _gpuLoadMaxDuringIdenticalTemp);
                                if (_gpuTempFrozen)
                                {
                                    TimeSpan frozenDuration = DateTime.UtcNow - _gpuTempFrozeAt;
                                    _logging?.Info($"✓ GPU temperature sensor recovered after {frozenDuration.TotalSeconds:F0}s freeze");
                                    _gpuTempFrozen = false;
                                }
                                _lastValidGpuTempBeforeFreeze = gpuTemp;
                            }

                            _lastGpuTempReading = gpuTemp;
                            // #177: the BIOS GPU sensor and the NVAPI die sensor can disagree by tens of
                            // degrees. On battery NVAPI only refreshes every 10 s, so writing the BIOS value
                            // on every poll in between made the reading flip between the two (spikes in the
                            // graph, fans chasing them). Keep the die reading while it is fresh.
                            if (!nvapiTempFresh)
                                _cachedGpuTemp = gpuTemp;
                        }
                    }

                    var rpms = _wmiBios.GetFanRpmDirect();
                    if (rpms.HasValue)
                    {
                        var (cpuRpm, gpuRpm) = rpms.Value;
                        _cachedCpuFanRpm = HpWmiBios.IsValidRpm(cpuRpm) ? cpuRpm : 0;
                        _cachedGpuFanRpm = HpWmiBios.IsValidRpm(gpuRpm) ? gpuRpm : 0;
                        _cachedFanRpmSource = RpmSource.WmiBios;
                    }
                    else
                    {
                        // V1 fallback: GetFanRpmDirect (0x38) not available, use GetFanLevel (0x2D)
                        // Fan levels are in krpm units (e.g., level 44 = 4400 RPM)
                        var levels = _wmiBios.GetFanLevel();
                        if (levels.HasValue)
                        {
                            var (fan1Level, fan2Level) = levels.Value;
                            int fan1Rpm = fan1Level * 100;
                            int fan2Rpm = fan2Level * 100;
                            _cachedCpuFanRpm = HpWmiBios.IsValidRpm(fan1Rpm) ? fan1Rpm : 0;
                            _cachedGpuFanRpm = HpWmiBios.IsValidRpm(fan2Rpm) ? fan2Rpm : 0;
                            _cachedFanRpmSource = RpmSource.Estimated;
                        }
                    }
                }
                
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 2: GPU metrics — Afterburner shared memory OR NVAPI
                // When Afterburner is running, read temp/clocks/power from its
                // shared memory (zero contention). NVAPI reduced to load+VRAM only.
                // ═══════════════════════════════════════════════════════════════

                bool onAcPowerForGpuTelemetry = IsOnAcPower();
                var expensiveGpuTelemetryInterval = !onAcPowerForGpuTelemetry
                    ? BatteryGpuTelemetryInterval
                    : _staticTraySamplingMode
                        ? StaticTrayGpuTelemetryInterval
                        : TimeSpan.Zero;

                _currentExpensiveGpuInterval = expensiveGpuTelemetryInterval;

                bool shouldRefreshExpensiveGpuTelemetry =
                    expensiveGpuTelemetryInterval == TimeSpan.Zero ||
                    (DateTime.UtcNow - _lastExpensiveGpuTelemetryUtc) >= expensiveGpuTelemetryInterval;

                // Display off: Windows is powering the adapter down, and a poll landing on that
                // transition hung it (0x9F, DXG power IRP timeout). The BIOS GPU temperature read
                // above keeps the fans informed meanwhile. See DisplayStateMonitor.
                if (DisplayStateMonitor.IsDisplayOff)
                {
                    shouldRefreshExpensiveGpuTelemetry = false;
                }

                if (!onAcPowerForGpuTelemetry)
                {
                    if (!_batteryGpuTelemetryThrottledLogged)
                    {
                        _logging?.Info($"[WmiBiosMonitor] Battery power detected — expensive NVAPI GPU telemetry throttled to every {(int)BatteryGpuTelemetryInterval.TotalSeconds}s");
                        _batteryGpuTelemetryThrottledLogged = true;
                    }
                }
                else
                {
                    _batteryGpuTelemetryThrottledLogged = false;
                }
                
                bool afterburnerProvidedData = false;
                
                // Try Afterburner shared memory first (eliminates NVAPI contention)
                if (shouldRefreshExpensiveGpuTelemetry && _afterburnerService?.IsMsiAfterburnerSharedMemoryAvailable == true)
                {
                    try
                    {
                        var abData = _afterburnerService.ReadAfterburnerGpuData();
                        if (abData != null)
                        {
                            // Keep coexistence conservative: prefer NVAPI + engine counters, but
                            // allow MAHM as fallback when NVAPI power/load endpoints degrade.
                            if (abData.CoreClockMhz > 0) _cachedGpuClockMhz = abData.CoreClockMhz;
                            if (abData.MemoryClockMhz > 0) _cachedGpuMemClockMhz = abData.MemoryClockMhz;

                            afterburnerProvidedData = true;

                            if (!_afterburnerCoexistenceActive)
                            {
                                _afterburnerCoexistenceActive = true;
                                _afterburnerService.AfterburnerCoexistenceActive = true;
                                _logging?.Info("[WmiBiosMonitor] ✓ Afterburner coexistence active — clocks from shared memory, NVAPI used for temp+load, worker fallback for power/load");
                            }

                            // In coexistence mode: NVAPI remains primary for temp/load/VRAM,
                            // Windows GPU Engine is secondary for load, and MAHM can recover
                            // load/power if NVAPI reports invalid or zero values.
                            if (_nvapi?.IsAvailable == true && !_nvapiMonitoringDisabled)
                            {
                                try
                                {
                                    var lightSample = _nvapi.GetLoadAndVramOnly();
                                    _gpuAsleepFromProbe = lightSample.GpuAsleep;
                                    double nvapiLoad = -1;

                                    if (lightSample.GpuTemperatureC > 0)
                                    {
                                        _cachedGpuTemp = lightSample.GpuTemperatureC;
                                        _lastNvapiGpuTempUtc = DateTime.UtcNow;
                                    }

                                    if (lightSample.GpuLoadPercent >= 0 && lightSample.GpuLoadPercent <= 100)
                                        nvapiLoad = lightSample.GpuLoadPercent;

                                    double mahmLoad = (abData.GpuLoadPercent >= 0 && abData.GpuLoadPercent <= 100)
                                        ? abData.GpuLoadPercent
                                        : -1;

                                    var engineLoad = TryReadWindowsGpuEngineLoadPercent();
                                    if (engineLoad > 0)
                                    {
                                        double chosenLoad = nvapiLoad >= 0 ? Math.Max(nvapiLoad, engineLoad) : engineLoad;
                                        string chosenSource = engineLoad >= nvapiLoad + 1.0 ? "WinGpuEngine" : "NVAPI";

                                        if (mahmLoad >= 0 && mahmLoad > chosenLoad + 1.0 && Math.Abs(mahmLoad - chosenLoad) <= 25.0)
                                        {
                                            chosenLoad = mahmLoad;
                                            chosenSource = "MAHM";
                                        }

                                        _cachedGpuLoad = chosenLoad;
                                        _gpuLoadSource = chosenSource;

                                        if (!_gpuEngineFallbackLogged && _gpuLoadSource == "WinGpuEngine")
                                        {
                                            _logging?.Info("[WmiBiosMonitor] GPU load source switched to Windows GPU Engine counters during Afterburner coexistence");
                                            _gpuEngineFallbackLogged = true;
                                        }
                                    }
                                    else if (nvapiLoad >= 0)
                                    {
                                        _cachedGpuLoad = nvapiLoad;
                                        _gpuLoadSource = "NVAPI";
                                    }
                                    else if (mahmLoad >= 0)
                                    {
                                        _cachedGpuLoad = mahmLoad;
                                        _gpuLoadSource = "MAHM";
                                    }

                                    _cachedGpuVramUsedMb = lightSample.VramUsedMb;
                                    _cachedGpuVramTotalMb = lightSample.VramTotalMb;

                                    var nvapiPowerWatts = _nvapi.GetGpuPowerWatts();
                                    var normalizedMahmPowerWatts = NormalizeAfterburnerPowerToWatts(abData.GpuPower, abData.GpuPowerUnit);
                                    double chosenPowerWatts = NormalizeGpuPowerWatts(
                                        nvapiPowerWatts > 0.1 ? nvapiPowerWatts : normalizedMahmPowerWatts,
                                        _cachedGpuLoad,
                                        nvapiPowerWatts > 0.1 ? "NVAPI" : "MAHM");

                                    _cachedGpuPowerWatts = StabilizePowerReading(
                                        chosenPowerWatts,
                                        ref _lastValidGpuPowerWatts,
                                        ref _consecutiveZeroGpuPowerReads,
                                        _cachedGpuLoad,
                                        _cachedGpuTemp);

                                    _nvapiConsecutiveFailures = 0;
                                }
                                catch (Exception ex)
                                {
                                    _logging?.Debug($"[WmiBiosMonitor] GPU cache update from Afterburner failed: {ex.Message}");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logging?.Debug($"[WmiBiosMonitor] Afterburner shared memory read failed: {ex.Message}");
                    }
                }
                
                // Detect Afterburner exit — fall back to full NVAPI
                if (!afterburnerProvidedData && _afterburnerCoexistenceActive)
                {
                    _afterburnerCoexistenceActive = false;
                    if (_afterburnerService != null)
                        _afterburnerService.AfterburnerCoexistenceActive = false;
                    _logging?.Info("[WmiBiosMonitor] Afterburner coexistence deactivated — returning to full NVAPI monitoring");
                }
                
                // Full NVAPI monitoring when Afterburner is NOT providing data
                // Auto-recover after cooldown period (RC-1 fix: no longer permanently disabled)
                if (shouldRefreshExpensiveGpuTelemetry && _nvapiMonitoringDisabled && DateTime.Now >= _nvapiDisabledUntil)
                {
                    _nvapiMonitoringDisabled = false;
                    _nvapiConsecutiveFailures = 0;
                    _logging?.Info($"[WmiBiosMonitor] NVAPI monitoring re-enabled after {NvapiRecoveryCooldownSeconds}s cooldown");
                }

                if (shouldRefreshExpensiveGpuTelemetry && !afterburnerProvidedData && _nvapi?.IsAvailable == true && !_nvapiMonitoringDisabled)
                {
                    if (Interlocked.CompareExchange(ref _nvapiCallInFlight, 1, 0) != 0)
                    {
                        // Previous NVAPI call is still wedged inside the driver after an outer ReadSampleAsync timeout.
                        // Do not stack another concurrent NVAPI call against a hung GPU driver.
                        _nvapiMonitoringDisabled = true;
                        _nvapiDisabledUntil = DateTime.Now.AddSeconds(NvapiRecoveryCooldownSeconds);
                        _logging?.Warn($"[WmiBiosMonitor] Previous NVAPI query still blocked in-flight — suspending NVAPI for {NvapiRecoveryCooldownSeconds}s");
                    }
                    else
                    {
                        try
                        {
                            var gpuSample = _nvapi.GetMonitoringSample();
                            _gpuAsleepFromProbe = gpuSample.GpuAsleep;

                            // A parked dGPU has nothing to report, and reporting it is what
                            // un-parks it. Leave the caches as they were rather than writing
                            // zeroes over them — VRAM capacity in particular is static, and
                            // zeroing it would read as a 0 GB card. SanitizeGpuTelemetry turns
                            // the probe result into TelemetryDataState.Inactive.
                            if (!gpuSample.GpuAsleep) ApplyGpuSample(gpuSample);

                            _nvapiConsecutiveFailures = 0; // Reset on success
                        }
                        catch (Exception ex)
                        {
                            _nvapiConsecutiveFailures++;
                            if (_nvapiConsecutiveFailures >= MaxNvapiFailuresBeforeDisable)
                            {
                                _nvapiMonitoringDisabled = true;
                                _nvapiDisabledUntil = DateTime.Now.AddSeconds(NvapiRecoveryCooldownSeconds);
                                _logging?.Warn($"[WmiBiosMonitor] NVAPI monitoring suspended for {NvapiRecoveryCooldownSeconds}s after {MaxNvapiFailuresBeforeDisable} consecutive failures: {ex.Message}");
                            }
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _nvapiCallInFlight, 0);
                        }
                    }
                }

                if (shouldRefreshExpensiveGpuTelemetry)
                {
                    _lastExpensiveGpuTelemetryUtc = DateTime.UtcNow;
                }
                
                // ═══════════════════════════════════════════════════════════════
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 3: Windows PerformanceCounter — CPU load
                // Uses a persistent counter (initialised in constructor) so no
                // Thread.Sleep() or per-poll allocation is needed. Each NextValue()
                // call returns the average CPU utilisation since the previous call,
                // which at 2-second poll intervals gives the correct interval average.
                // ═══════════════════════════════════════════════════════════════

                if (_cpuPerfCounterAvailable && _cpuPerfCounter != null)
                {
                    try
                    {
                        var load = _cpuPerfCounter.NextValue();
                        if (load >= 0 && load <= 100)
                            _cachedCpuLoad = load;
                    }
                    catch
                    {
                        // Counter became unavailable (e.g. performance counter service reset)
                        _cpuPerfCounterAvailable = false;
                    }
                }
                
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 3b: ACPI Thermal Zone — Higher-precision CPU temp
                // WMI BIOS returns integer-only temps; ACPI gives 0.1°C precision.
                // ═══════════════════════════════════════════════════════════════
                
                if (_acpiThermalAvailable && !_acpiZoneExcludedForSession)
                {
                    try
                    {
                        var acpiTemp = GetAcpiCpuTemperature();
                        if (acpiTemp > 0 && acpiTemp < 110)
                        {
                            var isUnchangedFrozenValue = _cpuTempFrozen && Math.Abs(acpiTemp - _lastAcpiCpuTempReading) < 0.1;
                            if (!AcpiZoneMayTakeCpuAuthority(_acpiZoneConfirmed, primaryCpuAuthoritySource != null ? _cachedCpuTemp : 0))
                            {
                                _logging?.Debug($"[WmiBiosMonitor] Ignoring unconfirmed ACPI zone {acpiTemp:F1}°C for CPU authority (current {_cachedCpuTemp:F1}°C)");
                            }
                            else if (!ShouldAcceptAcpiCpuReading(acpiTemp, _cachedCpuTemp, _cpuTempFrozen, _lastAcpiCpuTempReading, MaxAcpiDeltaFromWmiC))
                            {
                                _logging?.Debug($"[WmiBiosMonitor] Ignoring ACPI CPU outlier {acpiTemp:F1}°C (current {_cachedCpuTemp:F1}°C){(isUnchangedFrozenValue ? " - still the frozen value" : "")}");
                            }
                            else if (AcpiZoneStayedColdUnderLoad(acpiTemp, DateTime.UtcNow))
                            {
                                _acpiZoneExcludedForSession = true;
                                _logging?.Warn($"[WmiBiosMonitor] ACPI thermal zone stayed below {AcpiUnderLoadColdC:F0}°C ({acpiTemp:F1}°C) through {AcpiUnderLoadWindow.TotalMinutes:F0} minutes at {_cachedCpuLoad:F0}% CPU load; it is not the CPU and stays out for this session");
                            }
                            else
                            {
                                _cachedCpuTemp = acpiTemp;
                                primaryCpuAuthoritySource = "ACPI Thermal Zone";
                                primaryCpuAuthorityReason = "ACPI thermal zone accepted for CPU authority";

                                // Freeze detection for ACPI-sourced temps (fires when WMI BIOS is
                                // unavailable, e.g. non-HP devices with only ACPI thermal zones).
                                var acpiFreezeThreshold = (_cachedCpuLoad < 20 && _cachedCpuPowerWatts <= 15)
                                    ? IdleConsecutiveIdenticalTempReads
                                    : MaxConsecutiveIdenticalTempReads;

                                if (Math.Abs(acpiTemp - _lastAcpiCpuTempReading) < 0.1)
                                {
                                    _consecutiveIdenticalAcpiTempReads++;
                                    TrackLoadRangeDuringIdenticalTemp(
                                        _cachedCpuLoad,
                                        ref _acpiLoadMinDuringIdenticalTemp,
                                        ref _acpiLoadMaxDuringIdenticalTemp);

                                    if (_consecutiveIdenticalAcpiTempReads > acpiFreezeThreshold &&
                                        !_cpuTempFrozen &&
                                        IsIdenticalTempSuspicious(
                                            _consecutiveIdenticalAcpiTempReads,
                                            _acpiLoadMinDuringIdenticalTemp,
                                            _acpiLoadMaxDuringIdenticalTemp))
                                    {
                                        var nowUtc = DateTime.UtcNow;
                                        if ((nowUtc - _lastCpuFreezeWarnAt).TotalSeconds >= FreezeWarnCooldownSeconds)
                                        {
                                            _cpuTempFrozen = true;
                                            _cpuTempFrozeAt = nowUtc;
                                            _lastCpuFreezeWarnAt = nowUtc;
                                            _logging?.Warn($"🥶 CPU temperature appears frozen at {acpiTemp:F1}°C for {_consecutiveIdenticalAcpiTempReads} readings (load={_cachedCpuLoad:F0}%, power={_cachedCpuPowerWatts:F1}W, load swing during hold={LoadSwing(_acpiLoadMinDuringIdenticalTemp, _acpiLoadMaxDuringIdenticalTemp):F0}%)");
                                        }
                                    }
                                }
                                else
                                {
                                    _consecutiveIdenticalAcpiTempReads = 0;
                                    ResetLoadRangeDuringIdenticalTemp(
                                        ref _acpiLoadMinDuringIdenticalTemp,
                                        ref _acpiLoadMaxDuringIdenticalTemp);
                                    if (_cpuTempFrozen)
                                    {
                                        TimeSpan frozenDuration = DateTime.UtcNow - _cpuTempFrozeAt;
                                        _logging?.Info($"✓ CPU temperature sensor recovered after {frozenDuration.TotalSeconds:F0}s freeze");
                                        _cpuTempFrozen = false;
                                    }
                                }
                                _lastAcpiCpuTempReading = acpiTemp;
                            }
                        }
                    }
                    catch
                    {
                        _acpiThermalAvailable = false;
                    }
                }

                var fallbackApplied = TryApplyCpuTemperatureFallback();
                if (fallbackApplied)
                {
                    // The primary path wasn't accepted this tick - any in-progress confirmation
                    // toward switching to a primary source must not survive the gap.
                    ResetPendingCpuAuthorityIfMatches("WMI BIOS", "ACPI Thermal Zone");
                }
                else if (primaryCpuAuthoritySource != null)
                {
                    // Symmetric with the reset above: a primary-accepted tick means fallback
                    // wasn't proposed, so any in-progress confirmation toward switching into
                    // fallback must not survive either.
                    ResetPendingCpuAuthorityIfMatches("LHM Fallback", "LHM Worker Override");
                    RequestCpuTemperatureAuthority(primaryCpuAuthoritySource, primaryCpuAuthorityReason ?? "Primary CPU temperature accepted");
                }
                
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 3c: WMI Win32_Processor — CPU clock speed
                // Provides current CPU frequency in MHz.
                // ═══════════════════════════════════════════════════════════════
                
                if (DateTime.UtcNow - _lastCpuClockQueryUtc >= CpuClockQueryInterval)
                {
                    _lastCpuClockQueryUtc = DateTime.UtcNow;
                    try
                    {
                        var clockMhz = GetCpuCurrentClockMhz();
                        if (clockMhz > 0) _cachedCpuClockMhz = clockMhz;
                    }
                    catch
                    {
                        // WMI query may fail
                    }
                }
                
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 4: PawnIO MSR — CPU throttling detection
                // Only if PawnIO is available. NOT required for core monitoring.
                // ═══════════════════════════════════════════════════════════════
                
                if (_msrAccess != null)
                {
                    try
                    {
                        _cachedCpuThermalThrottling = _msrAccess.ReadThermalThrottlingStatus();
                        _cachedCpuPowerThrottling = _msrAccess.ReadPowerThrottlingStatus();
                        
                        // CPU package power via Intel RAPL MSR
                        double cpuPower = _msrAccess.ReadCpuPackagePowerWatts();
                        _cachedCpuPowerWatts = StabilizePowerReading(
                            cpuPower,
                            ref _lastValidCpuPowerWatts,
                            ref _consecutiveZeroCpuPowerReads,
                            _cachedCpuLoad,
                            _cachedCpuTemp);
                    }
                    catch
                    {
                        // MSR read failure is non-critical
                    }
                }

                TryApplyLoadFallback();
                TryApplyPowerFallback();
                TryApplyGpuTemperatureFallback();
                SanitizeGpuTelemetry();
                
                // ═══════════════════════════════════════════════════════════════
                // SOURCE 5: WMI — SSD Temperature + Battery Discharge Rate
                // ═══════════════════════════════════════════════════════════════
                
                if (_ssdTempAvailable && DateTime.UtcNow - _lastSsdTempQueryUtc >= SsdTempQueryInterval)
                {
                    _lastSsdTempQueryUtc = DateTime.UtcNow;
                    try
                    {
                        _cachedSsdTemp = GetSsdTemperature();
                    }
                    catch
                    {
                        _ssdTempAvailable = false;
                    }
                }
                
                // Battery discharge rate (only when on battery)
                if (!_batteryMonitoringDisabled && !IsOnAcPower())
                {
                    _cachedBatteryDischargeRate = GetBatteryDischargeRate();
                }
                else
                {
                    _cachedBatteryDischargeRate = 0;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"[WmiBiosMonitor] Update failed: {ex.Message}");
            }

            // Periodic diagnostic: log CPU/GPU load every 10 samples (~10s at 1s cadence)
            _updateReadingsCount++;
            if (_updateReadingsCount % 10 == 0)
            {
                _logging?.Info($"[WmiBiosMonitor] Periodic telemetry — CPU load: {_cachedCpuLoad:F0}% ({(_cpuPerfCounter != null ? "PerfCounter" : "unavailable")}), GPU load: {_cachedGpuLoad:F0}% ({_gpuLoadSource}), PCtr active: {_cpuPerfCounterAvailable}");
            }
        }

        private static double StabilizePowerReading(
            double reading,
            ref double lastValidReading,
            ref int consecutiveZeroReads,
            double loadPercent,
            double temperatureC)
        {
            if (reading > 0)
            {
                lastValidReading = reading;
                consecutiveZeroReads = 0;
                return reading;
            }

            consecutiveZeroReads++;
            bool systemLikelyActive = loadPercent >= ActiveLoadThresholdPercent || temperatureC >= ActiveTempThresholdC;

            if (systemLikelyActive && lastValidReading > 0 && consecutiveZeroReads <= MaxTransientZeroPowerReads)
            {
                return lastValidReading;
            }

            if (consecutiveZeroReads > MaxTransientZeroPowerReads)
            {
                lastValidReading = 0;
            }

            return 0;
        }
        
        private MonitoringSample BuildSampleFromCache()
        {
            var cpuTempState = GetTemperatureState(_cachedCpuTemp, IsServedCpuTempFrozen(_cpuTempFrozen, _cpuTemperatureAuthoritySource), false);
            var gpuTempState = _gpuInactive
                ? TelemetryDataState.Inactive
                : GetTemperatureState(_cachedGpuTemp, _gpuTempFrozen, false);

            return new MonitoringSample
            {
                Timestamp = DateTime.Now,
                
                // WMI BIOS — temps & fans
                CpuTemperatureC = _cachedCpuTemp,
                CpuTemperatureSource = _cpuTemperatureAuthoritySource,
                CpuTemperatureSourceReason = _cpuTemperatureAuthorityReason,
                GpuTemperatureC = _cachedGpuTemp,
                FanRpm = _cachedCpuFanRpm,
                Fan1Rpm = _cachedCpuFanRpm,
                Fan2Rpm = _cachedGpuFanRpm,
                GpuFanPercent = EstimateFanPercent(_cachedGpuFanRpm),
                CpuTemperatureState = cpuTempState,
                GpuTemperatureState = gpuTempState,
                CpuPowerState = GetPowerState(_cachedCpuPowerWatts),
                Fan1RpmState = GetRpmState(_cachedCpuFanRpm),
                Fan2RpmState = GetRpmState(_cachedGpuFanRpm),
                Fan1RpmSource = _cachedFanRpmSource,
                Fan2RpmSource = _cachedFanRpmSource,
                
                // PerformanceCounter — CPU load
                CpuLoadPercent = _cachedCpuLoad,
                
                // PawnIO MSR — CPU package power (Intel RAPL)
                CpuPowerWatts = _cachedCpuPowerWatts,
                
                // WMI — CPU clock
                CpuCoreClocksMhz = _cachedCpuClockMhz > 0 
                    ? new System.Collections.Generic.List<double> { _cachedCpuClockMhz } 
                    : new System.Collections.Generic.List<double>(),
                
                // NVAPI — GPU metrics
                GpuLoadPercent = _cachedGpuLoad,
                GpuPowerWatts = _cachedGpuPowerWatts,
                GpuClockMhz = _cachedGpuClockMhz,
                GpuMemoryClockMhz = _cachedGpuMemClockMhz,
                GpuVramUsageMb = _cachedGpuVramUsedMb,
                GpuVramTotalMb = _cachedGpuVramTotalMb,
                GpuName = _cachedGpuName,
                
                // WMI — RAM
                RamUsageGb = GetUsedMemoryGB(),
                RamTotalGb = GetTotalPhysicalMemoryGB(),
                
                // WMI — Battery
                BatteryChargePercent = GetBatteryCharge(),
                IsOnAcPower = IsOnAcPower(),
                BatteryDischargeRateW = _cachedBatteryDischargeRate,
                
                // PawnIO MSR — Throttling
                IsCpuThermalThrottling = _cachedCpuThermalThrottling,
                IsCpuPowerThrottling = _cachedCpuPowerThrottling,
                
                // GPU throttling estimation (based on temp thresholds)
                IsGpuThermalThrottling = _cachedGpuTemp >= 87, // Typical laptop GPU throttle point
                
                // SSD
                SsdTemperatureC = _cachedSsdTemp,
            };
        }
        
        private static int EstimateFanPercent(int rpm)
        {
            // Estimate percentage based on typical laptop fan range (0-5500 RPM)
            if (rpm <= 0) return 0;
            if (rpm >= 5500) return 100;
            return (int)(rpm / 55.0);
        }

        private bool TryApplyCpuTemperatureFallback()
        {
            bool lowAndLoaded = _cachedCpuTemp <= ImplausiblyLowCpuTempThresholdC &&
                                _cachedCpuLoad >= CpuLoadThresholdForLowTempFallbackPercent;
            bool lowAndHighPower = _cachedCpuTemp <= ImplausiblyLowCpuTempThresholdC &&
                                   _cachedCpuPowerWatts >= CpuPowerThresholdForLowTempFallbackWatts;
            bool fallbackHoldActive = DateTime.UtcNow < _cpuFallbackHoldUntilUtc;
            var nowUtc = DateTime.UtcNow;
            if (nowUtc < _cpuFallbackReadDisabledUntilUtc)
            {
                if (TryReuseLastWorkerCpuTemperature(nowUtc, "worker CPU fallback cooldown active"))
                {
                    return true;
                }

                return false;
            }

            bool shouldFallback = _workerBackedCpuTempOverrideEnabled ||
                                  _cpuTempFrozen ||
                                  lowAndLoaded ||
                                  lowAndHighPower ||
                                  fallbackHoldActive;

            bool suspectAuthorityMismatch = _cachedCpuTemp > 0 &&
                                            _cachedCpuTemp <= ImplausiblyLowCpuTempThresholdC &&
                                            (_cachedCpuLoad >= CpuLoadThresholdForAuthorityMismatchPercent ||
                                             _cachedCpuPowerWatts >= CpuPowerThresholdForAuthorityMismatchWatts);

            double preReadFallbackCpuTemp = 0;
            bool havePreReadFallbackCpuTemp = false;

            if (!shouldFallback && suspectAuthorityMismatch)
            {
                var mismatchMonitor = EnsureTempFallbackMonitor();
                if (mismatchMonitor != null)
                {
                    try
                    {
                        var mismatchTask = Task.Run(() => mismatchMonitor.GetCpuTemperature());
                        if (mismatchTask.Wait(TimeSpan.FromMilliseconds(CpuFallbackReadTimeoutMs)))
                        {
                            var candidate = mismatchTask.GetAwaiter().GetResult();
                            if (candidate > 0 && candidate < 110)
                            {
                                havePreReadFallbackCpuTemp = true;
                                preReadFallbackCpuTemp = candidate;

                                bool largeAuthorityGap =
                                    candidate >= CpuAuthorityMismatchFallbackMinTempC &&
                                    (candidate - _cachedCpuTemp) >= CpuAuthorityMismatchDeltaThresholdC;

                                if (largeAuthorityGap)
                                {
                                    _cpuAuthorityMismatchConsecutiveReadings++;
                                    if (_cpuAuthorityMismatchConsecutiveReadings >= CpuAuthorityMismatchConfirmReadings)
                                    {
                                        shouldFallback = true;
                                    }
                                }
                                else
                                {
                                    _cpuAuthorityMismatchConsecutiveReadings = 0;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logging?.Debug($"[WmiBiosMonitor] CPU authority mismatch probe failed: {ex.Message}");
                    }
                }
            }
            else if (!suspectAuthorityMismatch)
            {
                _cpuAuthorityMismatchConsecutiveReadings = 0;
            }

            if (!shouldFallback)
            {
                return false;
            }

            var fallbackMonitor = EnsureTempFallbackMonitor();
            if (fallbackMonitor == null)
            {
                return false;
            }

            try
            {
                var fallbackTask = Task.Run(() => fallbackMonitor.GetCpuTemperature());
                if (!fallbackTask.Wait(TimeSpan.FromMilliseconds(CpuFallbackReadTimeoutMs)))
                {
                    _cpuFallbackTimeoutStreak++;
                    var cooldownSeconds = CalculateCpuFallbackReadCooldownSeconds(_cpuFallbackTimeoutStreak);
                    _cpuFallbackReadDisabledUntilUtc = DateTime.UtcNow.AddSeconds(cooldownSeconds);
                    if (!_cpuFallbackTimeoutLogged)
                    {
                        _logging?.Warn($"[WmiBiosMonitor] CPU temp fallback timed out after {CpuFallbackReadTimeoutMs}ms — disabling fallback for {cooldownSeconds}s to keep monitoring responsive");
                        _cpuFallbackTimeoutLogged = true;
                    }

                    if (TryReuseLastWorkerCpuTemperature(DateTime.UtcNow, $"worker CPU read timed out after {CpuFallbackReadTimeoutMs}ms"))
                    {
                        return true;
                    }

                    return false;
                }

                double fallbackCpuTemp = fallbackTask.GetAwaiter().GetResult();
                if (!havePreReadFallbackCpuTemp)
                {
                    preReadFallbackCpuTemp = fallbackCpuTemp;
                    havePreReadFallbackCpuTemp = fallbackCpuTemp > 0 && fallbackCpuTemp < 110;
                }
                if (fallbackCpuTemp > 0 && fallbackCpuTemp < 110)
                {
                    _cpuFallbackTimeoutLogged = false;
                    _workerCpuTempReuseLogged = false;
                    _cpuFallbackTimeoutStreak = 0;
                    _cpuFallbackReadDisabledUntilUtc = DateTime.MinValue;
                    _lastWorkerCpuTempReading = fallbackCpuTemp;
                    _lastWorkerCpuTempReadingUtc = DateTime.UtcNow;

                    bool shouldApplyFallback = _workerBackedCpuTempOverrideEnabled ||
                                               _cachedCpuTemp <= 0 ||
                                               Math.Abs(fallbackCpuTemp - _cachedCpuTemp) >= 1.0;

                    if (shouldApplyFallback)
                    {
                        double previous = _cachedCpuTemp;
                        if (string.Equals(_cpuTemperatureAuthoritySource, "ACPI Thermal Zone", StringComparison.Ordinal))
                        {
                            _acpiColdRejections = IsAcpiZoneFarTooCold(previous, fallbackCpuTemp) ? _acpiColdRejections + 1 : 0;
                            if (_acpiColdRejections >= AcpiColdRejectionsBeforeExclusion && !_acpiZoneExcludedForSession)
                            {
                                _acpiZoneExcludedForSession = true;
                                _logging?.Warn($"[WmiBiosMonitor] ACPI thermal zone read {previous:F1}°C against {fallbackCpuTemp:F1}°C from the CPU sensor {_acpiColdRejections} times running; it is not the CPU and stays out for this session");
                            }
                        }
                        _cachedCpuTemp = fallbackCpuTemp;
                        _lastCpuTempReading = fallbackCpuTemp;

                        if (lowAndLoaded || lowAndHighPower || _cpuTempFrozen)
                        {
                            _cpuFallbackHoldUntilUtc = DateTime.UtcNow.AddSeconds(CpuFallbackHoldSeconds);
                        }

                        if (_workerBackedCpuTempOverrideEnabled && !_modelCpuTempPreferenceLogged)
                        {
                            _logging?.Info($"[WmiBiosMonitor] CPU temp source override active for model '{_systemModel}': using worker sensor ({fallbackCpuTemp:F1}°C)");
                            _modelCpuTempPreferenceLogged = true;
                        }
                        else if (!_cpuTempFallbackLogged)
                        {
                            _logging?.Warn($"[WmiBiosMonitor] CPU temp fallback active: WMI/ACPI reading looked invalid ({previous:F1}°C), using LibreHardwareMonitor ({fallbackCpuTemp:F1}°C)");
                            _cpuTempFallbackLogged = true;
                        }

                        var fallbackAuthoritySource = GetCpuFallbackAuthoritySource(_workerBackedCpuTempOverrideEnabled);
                        if (_workerBackedCpuTempOverrideEnabled)
                        {
                            // Deliberate, model-specific configuration choice, not a
                            // noise-driven signal decision - takes effect immediately rather
                            // than waiting for confirm readings.
                            SetCpuTemperatureAuthority(fallbackAuthoritySource, $"Model override active for '{_systemModel}'");
                        }
                        else
                        {
                            var fallbackAuthorityReason = $"WMI/ACPI authority rejected ({previous:F1}C) vs fallback ({fallbackCpuTemp:F1}C), load={_cachedCpuLoad:F0}%, power={_cachedCpuPowerWatts:F1}W";
                            RequestCpuTemperatureAuthority(fallbackAuthoritySource, fallbackAuthorityReason);
                        }

                        if (_cpuAuthorityMismatchConsecutiveReadings >= CpuAuthorityMismatchConfirmReadings)
                        {
                            SetCpuTemperatureAuthority(
                                "LHM Fallback",
                                $"Authority mismatch confirmed ({_cpuAuthorityMismatchConsecutiveReadings} reads): WMI {previous:F1}C vs fallback {preReadFallbackCpuTemp:F1}C");
                        }

                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"[WmiBiosMonitor] CPU temp fallback read failed: {ex.Message}");
            }

            // No usable worker reading this tick. On override models keep the last good one (if recent) rather than
            // handing authority back to the WMI value the override exists to avoid (#274).
            return TryReuseLastWorkerCpuTemperature(DateTime.UtcNow, "worker CPU read returned no usable value");
        }

        private bool TryReuseLastWorkerCpuTemperature(DateTime nowUtc, string reason)
        {
            if (!_workerBackedCpuTempOverrideEnabled ||
                !IsRecentWorkerCpuTemperatureUsable(_lastWorkerCpuTempReading, _lastWorkerCpuTempReadingUtc, nowUtc))
            {
                return false;
            }

            _cachedCpuTemp = _lastWorkerCpuTempReading;
            _lastCpuTempReading = _lastWorkerCpuTempReading;

            if (!_workerCpuTempReuseLogged)
            {
                var ageSeconds = (nowUtc - _lastWorkerCpuTempReadingUtc).TotalSeconds;
                _logging?.Warn($"[WmiBiosMonitor] CPU temp source override for '{_systemModel}' kept last good worker reading ({_lastWorkerCpuTempReading:F1}°C, age={ageSeconds:F0}s) because {reason}; rejecting WMI/ACPI fallback authority");
                _workerCpuTempReuseLogged = true;
            }

            SetCpuTemperatureAuthority("LHM Worker Override", $"Using last good worker CPU temperature because {reason}");
            return true;
        }

        private static bool IsRecentWorkerCpuTemperatureUsable(double cpuTemp, DateTime capturedUtc, DateTime nowUtc)
        {
            return cpuTemp > 0 &&
                   cpuTemp < 110 &&
                   capturedUtc != DateTime.MinValue &&
                   nowUtc >= capturedUtc &&
                   (nowUtc - capturedUtc).TotalSeconds <= WorkerCpuTempLastGoodGraceSeconds;
        }

        private static string GetCpuFallbackAuthoritySource(bool workerBackedModelOverride)
        {
            return workerBackedModelOverride ? "LHM Worker Override" : "LHM Fallback";
        }

        private void SetCpuTemperatureAuthority(string source, string reason)
        {
            var normalizedSource = string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim();
            var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "No reason supplied" : reason.Trim();

            if (string.Equals(_cpuTemperatureAuthoritySource, normalizedSource, StringComparison.Ordinal) &&
                string.Equals(_cpuTemperatureAuthorityReason, normalizedReason, StringComparison.Ordinal))
            {
                return;
            }

            if (!string.Equals(_cpuTemperatureAuthoritySource, normalizedSource, StringComparison.Ordinal))
            {
                _cpuTemperatureAuthoritySwitchCount++;
                var now = DateTime.UtcNow;
                _cpuTemperatureAuthorityLastSwitchUtc = now;
                var message = $"[WmiBiosMonitor] CPU thermal authority switched: {_cpuTemperatureAuthoritySource} -> {normalizedSource}; reason: {normalizedReason}";
                var shouldWarn = _cpuTemperatureAuthoritySwitchCount <= 3 ||
                    now - _cpuTemperatureAuthorityLastWarnUtc >= TimeSpan.FromSeconds(CpuAuthoritySwitchWarnCooldownSeconds);

                if (shouldWarn)
                {
                    _cpuTemperatureAuthorityLastWarnUtc = now;
                    _logging?.Warn(message);
                }
                else
                {
                    _logging?.Debug(message);
                }
            }

            _cpuTemperatureAuthoritySource = normalizedSource;
            _cpuTemperatureAuthorityReason = normalizedReason;
        }

        private static int CalculateCpuFallbackReadCooldownSeconds(int consecutiveTimeouts)
        {
            if (consecutiveTimeouts <= 1)
            {
                return CpuFallbackReadBaseCooldownSeconds;
            }

            var shift = Math.Min(consecutiveTimeouts - 1, 4);
            var cooldown = CpuFallbackReadBaseCooldownSeconds * (1 << shift);
            return Math.Min(cooldown, CpuFallbackReadMaxCooldownSeconds);
        }

        private static string GetSystemModel()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
                using var wmiResults1 = searcher.Get();
                foreach (var obj in wmiResults1)
                {
                    using (obj)
                    {
                        var model = obj["Model"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(model))
                        {
                            return model.Trim();
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return string.Empty;
        }

        private static bool ShouldPreferWorkerCpuTemp(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                return false;
            }

            return model.Contains("OMEN MAX 16", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("OMEN MAX Gaming Laptop", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("ah0000", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("ah000", StringComparison.OrdinalIgnoreCase) ||
                   // GitHub #129 / Discord 2026-05-25: OMEN 16-n0xxx / 8A43 WMI CPU temp
                   // can report a low skin/EC temperature while the Ryzen die is much hotter.
                   model.Contains("16-n0", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("16-xd0", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("16-ap0", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("8E35", StringComparison.OrdinalIgnoreCase) ||
                   // Discord report 2026-03-26: OMEN 17-ck1xxx random CPU temp drop to 40°C
                   // Same WMI sensor arbitration issue as ck2xxx/xd0xxx — prefer worker-backed temp.
                   // Fork Prototype-v42alpha/omencore (2026-12, OMEN 17-ck0, board 88FE): the same arbitration
                   // problem on the first generation of the series.
                   model.Contains("17-ck0", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("17-ck1", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("17-ck2", StringComparison.OrdinalIgnoreCase) ||
                   // GitHub #274: OMEN 15-en1xxx (88D2, BIOS F.30) answers 39 on all four WMI temperature indices.
                   // Each time the worker read hiccuped, authority fell back to that stuck value, and thermal
                   // protection read ~44 C for the last three minutes before a Windows thermal shutdown.
                   model.Contains("15-en1", StringComparison.OrdinalIgnoreCase);
        }

        private bool _loadFallbackLogged;

        private void TryApplyLoadFallback()
        {
            bool cpuNeedsFallback = _cachedCpuLoad <= 2.0 && (_cachedCpuPowerWatts >= 10.0 || _cachedCpuTemp >= 48.0);
            bool gpuNeedsFallback = _cachedGpuLoad <= 2.0 && (
                _cachedGpuPowerWatts >= 15.0 ||
                _cachedGpuTemp >= 50.0 ||
                _cachedGpuClockMhz >= 1200.0 ||
                _cachedGpuMemClockMhz >= 3000.0);

            if (!cpuNeedsFallback && !gpuNeedsFallback)
            {
                return;
            }

            try
            {
                bool cpuRecovered = false;
                bool gpuRecovered = false;

                LibreHardwareMonitorImpl? fallbackMonitor = null;

                if (cpuNeedsFallback)
                {
                    fallbackMonitor ??= EnsureTempFallbackMonitor();
                    if (fallbackMonitor == null)
                    {
                        cpuNeedsFallback = false;
                    }
                }

                if (cpuNeedsFallback)
                {
                    double cpuLoadFallback = fallbackMonitor!.GetCpuLoadPercent();
                    if (cpuLoadFallback > 0 && cpuLoadFallback <= 100)
                    {
                        _cachedCpuLoad = cpuLoadFallback;
                        cpuRecovered = true;
                    }
                }

                if (gpuNeedsFallback && !DisplayStateMonitor.IsDisplayOff)
                {
                    // First try Windows GPU engine counters (no worker dependency).
                    var gpuEngineLoad = TryReadWindowsGpuEngineLoadPercent();
                    if (gpuEngineLoad > _cachedGpuLoad + 1.0 && gpuEngineLoad <= 100)
                    {
                        _cachedGpuLoad = gpuEngineLoad;
                        gpuRecovered = true;

                        if (!_gpuEngineFallbackLogged)
                        {
                            _logging?.Info("[WmiBiosMonitor] GPU load fallback source: Windows GPU Engine counters");
                            _gpuEngineFallbackLogged = true;
                        }
                    }
                    else
                    {
                        fallbackMonitor ??= EnsureTempFallbackMonitor();
                        if (fallbackMonitor == null)
                        {
                            goto FinishFallback;
                        }

                        double gpuLoadFallback = fallbackMonitor.GetGpuLoadPercent();
                        if (gpuLoadFallback > _cachedGpuLoad + 1.0 && gpuLoadFallback <= 100)
                        {
                            _cachedGpuLoad = gpuLoadFallback;
                            gpuRecovered = true;
                        }
                    }

                    // Final safety net: infer a minimum plausible load from sustained GPU power.
                    // Prevents persistent low/stale percentages when vendor counters desync under coexistence.
                    if (_cachedGpuLoad < 15.0 && _cachedGpuPowerWatts >= 45.0)
                    {
                        var defaultTdp = _nvapi?.DefaultPowerLimitWatts > 0 ? _nvapi.DefaultPowerLimitWatts : 150;
                        var inferredLoad = Math.Clamp((_cachedGpuPowerWatts / defaultTdp) * 100.0, 15.0, 100.0);
                        if (inferredLoad > _cachedGpuLoad + 1.0)
                        {
                            _cachedGpuLoad = inferredLoad;
                            _gpuLoadSource = "PowerInferred";
                            gpuRecovered = true;
                        }
                    }
                }

            FinishFallback:

                if (!_loadFallbackLogged && (cpuRecovered || gpuRecovered))
                {
                    _logging?.Info("[WmiBiosMonitor] Load fallback active: using alternate sensors when primary sources report near-zero load");
                    _loadFallbackLogged = true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"[WmiBiosMonitor] Load fallback read failed: {ex.Message}");
            }
        }

        private double NormalizeAfterburnerPowerToWatts(double rawPower, string? unit)
        {
            if (!double.IsFinite(rawPower) || rawPower <= 0)
            {
                return 0;
            }

            int defaultTdp = _nvapi?.DefaultPowerLimitWatts > 0 ? _nvapi.DefaultPowerLimitWatts : 150;
            string normalizedUnit = (unit ?? string.Empty).Trim();

            if (normalizedUnit.Contains("W", StringComparison.OrdinalIgnoreCase))
            {
                return Math.Clamp(rawPower, 0, defaultTdp * 1.5);
            }

            if (normalizedUnit.Contains("%", StringComparison.OrdinalIgnoreCase))
            {
                return Math.Clamp((rawPower / 100.0) * defaultTdp, 0, defaultTdp * 1.5);
            }

            // Unknown MAHM unit: treat <=110 as percent, otherwise assume watts if plausible.
            if (rawPower <= 110)
            {
                return Math.Clamp((rawPower / 100.0) * defaultTdp, 0, defaultTdp * 1.5);
            }

            if (rawPower <= defaultTdp * 1.5)
            {
                return rawPower;
            }

            // Last-resort for suspiciously large values (e.g. percent-like without unit):
            // clamp to a plausible upper bound instead of surfacing 0W.
            return defaultTdp * 1.5;
        }

        private double NormalizeGpuPowerWatts(double rawPowerWatts, double gpuLoadPercent, string source)
        {
            if (!double.IsFinite(rawPowerWatts) || rawPowerWatts <= 0)
            {
                return 0;
            }

            var gpuName = _nvapi?.GpuName ?? _cachedGpuName;
            var defaultTdp = _nvapi?.DefaultPowerLimitWatts > 0
                ? _nvapi.DefaultPowerLimitWatts
                : EstimateLaptopGpuTdp(gpuName);
            if (defaultTdp <= 0)
            {
                defaultTdp = 150;
            }

            var laptopGpu = IsLaptopGpuName(gpuName) || EstimateLaptopGpuTdp(gpuName) > 0;
            var plausibleMaxWatts = laptopGpu
                ? Math.Min(210, Math.Max(150, defaultTdp + 50))
                : 600;

            if (rawPowerWatts <= plausibleMaxWatts)
            {
                return Math.Round(rawPowerWatts, 1);
            }

            if (laptopGpu && rawPowerWatts / 10.0 <= plausibleMaxWatts)
            {
                var converted = Math.Round(rawPowerWatts / 10.0, 1);
                _logging?.Debug($"[WmiBiosMonitor] Normalized implausible {source} GPU power reading {rawPowerWatts:F1}W -> {converted:F1}W for {gpuName}");
                return converted;
            }

            if (gpuLoadPercent < 50)
            {
                _logging?.Debug($"[WmiBiosMonitor] Suppressed implausible {source} GPU power reading {rawPowerWatts:F1}W at {gpuLoadPercent:F0}% load for {gpuName}");
                return 0;
            }

            _logging?.Debug($"[WmiBiosMonitor] Clamped implausible {source} GPU power reading {rawPowerWatts:F1}W to {plausibleMaxWatts:F1}W for {gpuName}");
            return plausibleMaxWatts;
        }

        private static bool IsLaptopGpuName(string? gpuName)
        {
            return !string.IsNullOrWhiteSpace(gpuName) &&
                   gpuName.Contains("Laptop", StringComparison.OrdinalIgnoreCase);
        }

        private static int EstimateLaptopGpuTdp(string? gpuName)
        {
            if (string.IsNullOrWhiteSpace(gpuName))
            {
                return 0;
            }

            if (gpuName.Contains("5090", StringComparison.OrdinalIgnoreCase)) return 175;
            if (gpuName.Contains("5080", StringComparison.OrdinalIgnoreCase)) return 150;
            if (gpuName.Contains("5070", StringComparison.OrdinalIgnoreCase)) return 115;
            if (gpuName.Contains("5060", StringComparison.OrdinalIgnoreCase)) return 115;
            if (gpuName.Contains("4090", StringComparison.OrdinalIgnoreCase)) return 150;
            if (gpuName.Contains("4080", StringComparison.OrdinalIgnoreCase)) return 150;
            if (gpuName.Contains("4070", StringComparison.OrdinalIgnoreCase)) return 140;
            if (gpuName.Contains("4060", StringComparison.OrdinalIgnoreCase)) return 115;
            if (gpuName.Contains("4050", StringComparison.OrdinalIgnoreCase)) return 115;
            if (gpuName.Contains("3080", StringComparison.OrdinalIgnoreCase)) return 150;
            if (gpuName.Contains("3070", StringComparison.OrdinalIgnoreCase)) return 125;
            if (gpuName.Contains("3060", StringComparison.OrdinalIgnoreCase)) return 115;

            return 0;
        }

        private double TryReadWindowsGpuEngineLoadPercent() => _gpuEngineLoad.ReadLoadPercent();

        private void TryApplyPowerFallback()
        {
            bool cpuNeedsFallback = _msrAccess == null || (_cachedCpuPowerWatts <= 0.1 &&
                                    (_cachedCpuLoad >= 8.0 || _cachedCpuTemp >= 45.0));
            bool gpuNeedsFallback = _cachedGpuPowerWatts <= 0.1 &&
                                    (_cachedGpuLoad >= 8.0 || _cachedGpuTemp >= 45.0);

            if (!cpuNeedsFallback && !gpuNeedsFallback)
            {
                return;
            }

            var fallbackMonitor = EnsureTempFallbackMonitor();
            if (fallbackMonitor == null)
            {
                return;
            }

            try
            {
                if (cpuNeedsFallback)
                {
                    double cpuPowerFallback = fallbackMonitor.GetCpuPowerWatts();
                    if (cpuPowerFallback > 0.1)
                    {
                        _cachedCpuPowerWatts = cpuPowerFallback;
                        _lastValidCpuPowerWatts = cpuPowerFallback;
                        _consecutiveZeroCpuPowerReads = 0;
                    }
                    else if (_msrAccess == null)
                    {
                        // On systems without MSR power support, avoid pinning a stale initial value forever.
                        _cachedCpuPowerWatts = 0;
                    }
                }

                if (gpuNeedsFallback)
                {
                    double gpuPowerFallback = NormalizeGpuPowerWatts(
                        fallbackMonitor.GetGpuPowerWatts(),
                        _cachedGpuLoad,
                        "LHM fallback");
                    if (gpuPowerFallback > 0.1)
                    {
                        _cachedGpuPowerWatts = gpuPowerFallback;
                        _lastValidGpuPowerWatts = gpuPowerFallback;
                        _consecutiveZeroGpuPowerReads = 0;
                    }
                }

                if (!_powerFallbackLogged && ((_cachedCpuPowerWatts > 0.1 && cpuNeedsFallback) || (_cachedGpuPowerWatts > 0.1 && gpuNeedsFallback)))
                {
                    _logging?.Info("[WmiBiosMonitor] Power fallback active: using LibreHardwareMonitor power sensors when primary sources report 0W under load");
                    _powerFallbackLogged = true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"[WmiBiosMonitor] Power fallback read failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Copies an NVAPI snapshot into the telemetry caches. Only called for a sample that
        /// was actually measured — see the D3 guard at the call site.
        /// </summary>
        private void ApplyGpuSample(GpuMonitoringSample gpuSample)
        {
            _cachedGpuLoad = gpuSample.GpuLoadPercent;
            _gpuLoadSource = "NVAPI";
            _cachedGpuPowerWatts = StabilizePowerReading(
                NormalizeGpuPowerWatts(gpuSample.GpuPowerWatts, gpuSample.GpuLoadPercent, "NVAPI"),
                ref _lastValidGpuPowerWatts,
                ref _consecutiveZeroGpuPowerReads,
                gpuSample.GpuLoadPercent,
                gpuSample.GpuTemperatureC > 0 ? gpuSample.GpuTemperatureC : _cachedGpuTemp);
            _cachedGpuClockMhz = gpuSample.CoreClockMhz;
            _cachedGpuMemClockMhz = gpuSample.MemoryClockMhz;
            _cachedGpuVramUsedMb = gpuSample.VramUsedMb;
            _cachedGpuVramTotalMb = gpuSample.VramTotalMb;

            // If NVAPI returns a GPU temp, prefer it over WMI BIOS
            // (NVAPI reads directly from the GPU die sensor, higher precision)
            if (gpuSample.GpuTemperatureC > 0)
            {
                _cachedGpuTemp = gpuSample.GpuTemperatureC;
                _lastNvapiGpuTempUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// #285: without NVAPI (an AMD Radeon dGPU, or no NVIDIA driver) the only GPU temperature
        /// was the BIOS sensor, which on the OMEN 16-c0 (8902) answers the same ~27 C on every
        /// index while the RX 6600M die sits at 50-60 C. The hardware worker reads the die sensor
        /// through LibreHardwareMonitor, so use it there. Boards with NVAPI are unchanged.
        /// </summary>
        private void TryApplyGpuTemperatureFallback()
        {
            bool nvapiLive = _nvapi?.IsAvailable == true && !_nvapiMonitoringDisabled;
            if (nvapiLive) return;

            var fallbackMonitor = EnsureTempFallbackMonitor();
            if (fallbackMonitor == null) return;

            try
            {
                double workerTemp = fallbackMonitor.GetGpuTemperature();
                if (!IsUsableWorkerGpuTemperature(workerTemp)) return;

                if (!_workerGpuTempLogged)
                {
                    _logging?.Info($"[WmiBiosMonitor] GPU temperature from the hardware worker's die sensor ({workerTemp:F1}C; BIOS sensor read {_cachedGpuTemp:F1}C) - NVAPI not available");
                    _workerGpuTempLogged = true;
                }
                _cachedGpuTemp = workerTemp;
                // A freeze flag describes the BIOS sensor; the value served now is the live die reading.
                _gpuTempFrozen = false;
            }
            catch (Exception ex)
            {
                _logging?.Debug($"[WmiBiosMonitor] Worker GPU temperature read failed: {ex.Message}");
            }
        }

        /// <summary>0 means the worker has no GPU die sensor (or the GPU is parked); keep the BIOS value then.</summary>
        internal static bool IsUsableWorkerGpuTemperature(double workerTempC) =>
            workerTempC >= 15.0 && workerTempC <= 110.0;

        /// <summary>
        /// #177: an NVAPI die temperature counts as fresh until the next scheduled refresh is due,
        /// plus 5 s of slack for a slow poll. Past that (NVAPI failing, GPU parked, or never read)
        /// the BIOS GPU sensor is used again.
        /// </summary>
        internal static bool NvapiGpuTempIsFresh(DateTime lastNvapiUtc, DateTime nowUtc, TimeSpan refreshInterval)
        {
            if (lastNvapiUtc == DateTime.MinValue) return false;
            return nowUtc - lastNvapiUtc <= refreshInterval + TimeSpan.FromSeconds(5);
        }

        private void SanitizeGpuTelemetry()
        {
            // The PnP power state is authoritative and costs nothing to read, so when it says
            // D3 there is no need to infer inactivity from telemetry — nor any way to, since
            // the readings that would carry the evidence are the ones being skipped.
            //
            // Conditioned on NVAPI still being live: the flag is only refreshed by the paths
            // that poll it, so if NVAPI drops out while the GPU is asleep it would otherwise
            // latch the GPU as inactive for the rest of the session.
            if (_gpuAsleepFromProbe && _nvapi?.IsAvailable == true && !_nvapiMonitoringDisabled)
            {
                _consecutiveGpuInactiveReads = 0;
                _gpuInactive = true;
                _cachedGpuTemp = 0;
                _cachedGpuLoad = 0;
                _cachedGpuPowerWatts = 0;
                _cachedGpuClockMhz = 0;
                _cachedGpuMemClockMhz = 0;
                _cachedGpuVramUsedMb = 0;
                return;
            }

            // Hybrid iGPU+dGPU systems can surface a small non-zero GPU power value even when
            // the discrete GPU is effectively inactive (Optimus power-saving path). Treat dGPU
            // as active only when we see stronger discrete-activity signals.
            bool hasDiscreteGpuActivity = _cachedGpuTemp > 0 ||
                                          _cachedGpuClockMhz >= 300.0 ||
                                          _cachedGpuMemClockMhz >= 500.0 ||
                                          _cachedGpuLoad >= 3.0 ||
                                          _cachedGpuVramUsedMb >= 128.0 ||
                                          _cachedGpuPowerWatts >= 15.0;

            bool inactiveNow = !hasDiscreteGpuActivity;
            _consecutiveGpuInactiveReads = inactiveNow ? _consecutiveGpuInactiveReads + 1 : 0;
            _gpuInactive = _consecutiveGpuInactiveReads >= 3;

            if (_gpuInactive)
            {
                _cachedGpuTemp = 0;
                _cachedGpuLoad = 0;
                _cachedGpuPowerWatts = 0;
                _cachedGpuClockMhz = 0;
                _cachedGpuMemClockMhz = 0;
                _cachedGpuVramUsedMb = 0;
                return;
            }

            if (_cachedGpuTemp <= 0)
            {
                return;
            }

            if (_cachedGpuTemp < 15 || _cachedGpuTemp > 110)
            {
                _cachedGpuTemp = 0;
                return;
            }

        }

        /// <summary>
        /// Whether the CPU temperature handed out is the frozen one. The freeze is detected on the
        /// WMI/ACPI value; once the worker sensor has taken over CPU authority the value served is
        /// live, so it is not stale even though the WMI sensor still is.
        /// </summary>
        internal static bool IsServedCpuTempFrozen(bool wmiCpuTempFrozen, string authoritySource) =>
            wmiCpuTempFrozen && !(authoritySource ?? string.Empty).StartsWith("LHM", StringComparison.Ordinal);

        private static TelemetryDataState GetTemperatureState(double value, bool isFrozen, bool isInactive)
        {
            if (isInactive) return TelemetryDataState.Inactive;
            if (value <= 0) return TelemetryDataState.Unavailable;
            if (double.IsNaN(value) || double.IsInfinity(value)) return TelemetryDataState.Invalid;
            if (value < 0 || value > 120) return TelemetryDataState.Invalid;
            if (isFrozen) return TelemetryDataState.Stale;
            return TelemetryDataState.Valid;
        }

        private static TelemetryDataState GetPowerState(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return TelemetryDataState.Invalid;
            if (value < 0) return TelemetryDataState.Invalid;
            if (value == 0) return TelemetryDataState.Zero;
            return TelemetryDataState.Valid;
        }

        private static TelemetryDataState GetRpmState(int rpm)
        {
            if (rpm < 0) return TelemetryDataState.Invalid;
            if (rpm == 0) return TelemetryDataState.Zero;
            if (rpm > 8000) return TelemetryDataState.Invalid;
            return TelemetryDataState.Valid;
        }

        private LibreHardwareMonitorImpl? EnsureTempFallbackMonitor()
        {
            var disableLhm = Environment.GetEnvironmentVariable("OMENCORE_DISABLE_LHM");
            if (string.Equals(disableLhm, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(disableLhm, "true", StringComparison.OrdinalIgnoreCase))
            {
                if (!_lhmFallbackDisabledLogged)
                {
                    _logging?.Info("[WmiBiosMonitor] LibreHardwareMonitor fallback disabled via OMENCORE_DISABLE_LHM; using WMI/NVAPI/PawnIO-only telemetry");
                    _lhmFallbackDisabledLogged = true;
                }
                return null;
            }

            if (_tempFallbackMonitor != null)
            {
                return _tempFallbackMonitor;
            }

            if (_tempFallbackInitAttempted)
            {
                return null;
            }

            _tempFallbackInitAttempted = true;

            try
            {
                bool orphanTimeoutEnabled = true;
                int orphanTimeoutMinutes = 5;

                try
                {
                    var cfg = AppHost.Configuration?.Config;
                    if (cfg != null)
                    {
                        orphanTimeoutEnabled = cfg.HardwareWorkerOrphanTimeoutEnabled;
                        orphanTimeoutMinutes = cfg.HardwareWorkerOrphanTimeoutMinutes;
                    }
                }
                catch
                {
                    // Keep safe defaults when configuration is unavailable during early startup.
                }

                var useWorker = !string.IsNullOrEmpty(ResolveWorkerExecutablePath());

                _tempFallbackMonitor = new LibreHardwareMonitorImpl(
                    msg => _logging?.Debug($"[TempFallback] {msg}"),
                    useWorker: useWorker,
                    msrAccess: null,
                    orphanTimeoutEnabled: orphanTimeoutEnabled,
                    orphanTimeoutMinutes: orphanTimeoutMinutes);

                _logging?.Info(useWorker
                    ? "[WmiBiosMonitor] Initialized LibreHardwareMonitor fallback worker for resilient telemetry recovery"
                    : "[WmiBiosMonitor] Initialized in-process LibreHardwareMonitor fallback for on-demand recovery only");
                return _tempFallbackMonitor;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"[WmiBiosMonitor] Failed to initialize CPU temp fallback monitor: {ex.Message}");
                return null;
            }
        }

        private void TryPrelaunchHardwareWorker()
        {
            if (Interlocked.Exchange(ref _workerPrelaunchAttempted, 1) != 0)
            {
                return;
            }

            try
            {
                var disableLhm = Environment.GetEnvironmentVariable("OMENCORE_DISABLE_LHM");
                if (string.Equals(disableLhm, "1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(disableLhm, "true", StringComparison.OrdinalIgnoreCase))
                {
                    _logging?.Info("[WmiBiosMonitor] Skipping worker prelaunch because OMENCORE_DISABLE_LHM is enabled");
                    return;
                }

                var workerPath = ResolveWorkerExecutablePath();
                if (string.IsNullOrEmpty(workerPath) || !File.Exists(workerPath))
                {
                    if (IsLikelyPortableRuntime())
                    {
                        _logging?.Info("[WmiBiosMonitor] Hardware worker prelaunch skipped in portable mode: OmenCore.HardwareWorker.exe not found in expected paths");
                    }
                    else
                    {
                        _logging?.Warn("[WmiBiosMonitor] Hardware worker prelaunch skipped: OmenCore.HardwareWorker.exe not found in expected paths");
                    }
                    return;
                }

                bool orphanTimeoutEnabled = true;
                int orphanTimeoutMinutes = 5;
                try
                {
                    var cfg = AppHost.Configuration?.Config;
                    if (cfg != null)
                    {
                        orphanTimeoutEnabled = cfg.HardwareWorkerOrphanTimeoutEnabled;
                        orphanTimeoutMinutes = cfg.HardwareWorkerOrphanTimeoutMinutes;
                    }
                }
                catch (Exception ex)
                {
                    _logging?.Debug($"[WmiBiosMonitor] Using default worker orphan timeout settings due to config read failure: {ex.Message}");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = workerPath,
                    Arguments = $"{Environment.ProcessId} {orphanTimeoutEnabled} {Math.Clamp(orphanTimeoutMinutes, 1, 60)}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                };

                lock (_workerPrelaunchLock)
                {
                    if (_prelaunchedWorkerProcess != null)
                    {
                        try
                        {
                            if (!_prelaunchedWorkerProcess.HasExited)
                            {
                                _logging?.Info($"[WmiBiosMonitor] Hardware worker already running (PID: {_prelaunchedWorkerProcess.Id}) — skipping duplicate prelaunch");
                                return;
                            }
                        }
                        catch (Exception)
                        {
                            // Process handle inaccessible or already exited; safe to replace.
                        }

                        try { _prelaunchedWorkerProcess.Dispose(); } catch (Exception) { /* best-effort handle cleanup */ }
                        _prelaunchedWorkerProcess = null;
                    }

                    // Also skip if another HardwareWorker process (e.g., owned by HardwareWorkerClient) is alive.
                    try
                    {
                        var existing = Process.GetProcessesByName("OmenCore.HardwareWorker");
                        if (existing.Length > 0)
                        {
                            _logging?.Info($"[WmiBiosMonitor] Hardware worker process already alive (PID: {existing[0].Id}) — skipping duplicate prelaunch");
                            foreach (var p in existing) { try { p.Dispose(); } catch (Exception) { /* best-effort handle cleanup */ } }
                            return;
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore process enumeration failures and fall through to mutex-guarded launch.
                    }

                    var started = Process.Start(startInfo);
                    if (started != null)
                    {
                        _prelaunchedWorkerProcess = started;
                        _logging?.Info($"[WmiBiosMonitor] Hardware worker prelaunch started (PID: {started.Id})");
                    }
                    else
                    {
                        _logging?.Warn("[WmiBiosMonitor] Hardware worker prelaunch returned null process handle");
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"[WmiBiosMonitor] Hardware worker prelaunch failed: {ex.Message}");
            }
        }

        private static string? ResolveWorkerExecutablePath()
        {
            try
            {
                var appDir = AppDomain.CurrentDomain.BaseDirectory;
                foreach (var candidate in EnumerateWorkerExecutableCandidates(appDir))
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WmiBiosMonitor] ResolveWorkerExecutablePath failed: {ex.Message}");
            }

            return null;
        }

        private static bool IsLikelyPortableRuntime()
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    return false;
                }

                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OmenCore");
                if (key != null)
                {
                    return false;
                }

                using var keyUser = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OmenCore");
                if (keyUser != null)
                {
                    return false;
                }

                var baseDir = AppContext.BaseDirectory;
                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

                if (!string.IsNullOrEmpty(baseDir) &&
                    (baseDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase) ||
                     baseDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(baseDir) &&
                    (File.Exists(Path.Combine(baseDir, "unins000.exe")) ||
                     File.Exists(Path.Combine(baseDir, "Uninstall.exe"))))
                {
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WmiBiosMonitor] IsLikelyPortableRuntime fallback due to exception: {ex.Message}");
                return true;
            }
        }

        private static IEnumerable<string> EnumerateWorkerExecutableCandidates(string appDir)
        {
            // Check the directory of the running exe first — most reliable for single-file self-contained
            // builds where AppDomain.CurrentDomain.BaseDirectory may differ from the exe's location.
            var processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(processDir) &&
                !string.Equals(processDir, appDir, StringComparison.OrdinalIgnoreCase))
            {
                yield return Path.Combine(processDir, "OmenCore.HardwareWorker.exe");
            }

            yield return Path.Combine(appDir, "OmenCore.HardwareWorker.exe");

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(programFiles, "OmenCore", "OmenCore.HardwareWorker.exe");

            var current = new DirectoryInfo(appDir);
            while (current != null)
            {
                yield return Path.Combine(current.FullName, "OmenCore.HardwareWorker.exe");
                yield return Path.Combine(current.FullName, "src", "OmenCore.HardwareWorker", "bin", "Release", "net8.0-windows", "OmenCore.HardwareWorker.exe");
                yield return Path.Combine(current.FullName, "src", "OmenCore.HardwareWorker", "bin", "Release", "net8.0-windows", "win-x64", "OmenCore.HardwareWorker.exe");
                yield return Path.Combine(current.FullName, "src", "OmenCore.HardwareWorker", "bin", "Debug", "net8.0-windows", "OmenCore.HardwareWorker.exe");
                yield return Path.Combine(current.FullName, "src", "OmenCore.HardwareWorker", "bin", "Debug", "net8.0-windows", "win-x64", "OmenCore.HardwareWorker.exe");
                yield return Path.Combine(current.FullName, "publish", "win-x64", "OmenCore.HardwareWorker.exe");
                current = current.Parent;
            }
        }
        
        // Total physical RAM cannot change while Windows is running, so it is safe (and much
        // cheaper) to query WMI for it once and reuse the value forever, instead of re-querying
        // on every monitoring tick (this was previously called twice per tick from this class
        // alone: once directly and once nested inside GetUsedMemoryGB).
        private static double? _cachedTotalPhysicalMemoryGB;

        private static double GetTotalPhysicalMemoryGB()
        {
            if (_cachedTotalPhysicalMemoryGB.HasValue)
            {
                return _cachedTotalPhysicalMemoryGB.Value;
            }

            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
                using var wmiResults2 = searcher.Get();
                foreach (var obj in wmiResults2)
                {
                    using (obj)
                    {
                        if (obj["TotalPhysicalMemory"] is ulong bytes)
                        {
                            _cachedTotalPhysicalMemoryGB = bytes / (1024.0 * 1024 * 1024);
                            return _cachedTotalPhysicalMemoryGB.Value;
                        }
                    }
                }
            }
            catch
            {
                // WMI query failed — return safe default; static method has no access to instance logger
            }
            return 16; // Not cached: a transient WMI failure can retry on the next call.
        }

        private static double GetUsedMemoryGB()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT FreePhysicalMemory FROM Win32_OperatingSystem");
                using var wmiResults3 = searcher.Get();
                foreach (var obj in wmiResults3)
                {
                    using (obj)
                    {
                        if (obj["FreePhysicalMemory"] is ulong freeKb)
                        {
                            double totalGb = GetTotalPhysicalMemoryGB();
                            double freeGb = freeKb / (1024.0 * 1024);
                            return totalGb - freeGb;
                        }
                    }
                }
            }
            catch
            {
                // WMI query failed — return safe default; static method has no access to instance logger
            }
            return 8; // Default assumption
        }
        
        private double GetBatteryCharge()
        {
            // If battery monitoring is disabled (dead/removed battery), skip WMI query entirely
            if (_batteryMonitoringDisabled) return _cachedBatteryChargePercent >= 0 ? _cachedBatteryChargePercent : 100;
            
            // Cooldown: don't query Win32_Battery more than once every 10 seconds
            if (DateTime.Now - _lastBatteryQuery < _batteryQueryCooldown) return _cachedBatteryChargePercent >= 0 ? _cachedBatteryChargePercent : 100;
            _lastBatteryQuery = DateTime.Now;
            
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT EstimatedChargeRemaining FROM Win32_Battery");
                using var results = searcher.Get();
                bool foundBattery = false;
                
                foreach (var obj in results)
                {
                    foundBattery = true;
                    if (obj["EstimatedChargeRemaining"] is ushort charge)
                    {
                        _cachedBatteryChargePercent = charge;
                        if (charge == 0 && IsOnAcPower())
                        {
                            _consecutiveZeroBatteryReads++;
                            if (_consecutiveZeroBatteryReads >= MaxZeroBatteryReadsBeforeDisable)
                            {
                                _batteryMonitoringDisabled = true;
                                _logging?.Warn("[WmiBiosMonitor] Dead battery detected (0% on AC for 3+ reads) — disabling battery WMI queries to prevent EC timeouts");
                                return _cachedBatteryChargePercent;
                            }
                        }
                        else
                        {
                            _consecutiveZeroBatteryReads = 0;
                        }
                        return charge;
                    }
                }
                
                if (!foundBattery)
                {
                    // No battery found in WMI — likely removed or not present
                    _batteryMonitoringDisabled = true;
                    _logging?.Info("[WmiBiosMonitor] No battery detected in Win32_Battery — disabling battery queries");
                    return _cachedBatteryChargePercent >= 0 ? _cachedBatteryChargePercent : 100;
                }
            }
            catch (Exception ex)
            {
                // WMI query failed — could be EC timeout on dead battery
                _consecutiveZeroBatteryReads++;
                if (_consecutiveZeroBatteryReads >= MaxZeroBatteryReadsBeforeDisable)
                {
                    _batteryMonitoringDisabled = true;
                    _logging?.Warn($"[WmiBiosMonitor] Battery WMI queries failing repeatedly ({ex.Message}) — disabling to prevent EC timeouts");
                }
                return _cachedBatteryChargePercent >= 0 ? _cachedBatteryChargePercent : 100;
            }
            return _cachedBatteryChargePercent >= 0 ? _cachedBatteryChargePercent : 100;
        }
        
        private bool IsOnAcPower()
        {
            // If battery monitoring disabled, assume AC (dead battery = always plugged in)
            if (_batteryMonitoringDisabled) return true;
            
            try
            {
                // Use GetSystemPowerStatus first — doesn't go through EC
                return OmenCore.Utils.PowerStatusHelper.IsAcPowerOnline();
            }
            catch (Exception ex)
            {
                _logging?.Warn($"[WmiBiosMonitor] {nameof(IsOnAcPower)} SystemInformation query failed: {ex.Message}");
            }
            
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT BatteryStatus FROM Win32_Battery");
                using var wmiResults4 = searcher.Get();
                foreach (var obj in wmiResults4)
                {
                    using var wmiObject4 = obj;
                    // BatteryStatus: 1=Discharging, 2=AC Power, 3-9 various charging states
                    if (obj["BatteryStatus"] is ushort status)
                    {
                        return status >= 2; // 2+ means on AC power or charging
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"[WmiBiosMonitor] {nameof(IsOnAcPower)} Win32_Battery query failed: {ex.Message}");
            }
            return true; // Assume AC if we can't determine
        }
        
        /// <summary>
        /// Externally disable battery monitoring (e.g., from config setting).
        /// </summary>
        public void DisableBatteryMonitoring()
        {
            _batteryMonitoringDisabled = true;
            _logging?.Info("[WmiBiosMonitor] Battery monitoring disabled by config");
        }
        
        /// <summary>
        /// Get SSD/NVMe temperature via WMI storage driver.
        /// </summary>
        private double GetSsdTemperature()
        {
            try
            {
                // Try MSFT_PhysicalDisk first (Windows 10+)
                using var searcher = new System.Management.ManagementObjectSearcher(
                    @"root\Microsoft\Windows\Storage",
                    "SELECT Temperature FROM MSFT_StorageReliabilityCounter");
                using var wmiResults5 = searcher.Get();
                foreach (var obj in wmiResults5)
                {
                    using var wmiObject5 = obj;
                    if (obj["Temperature"] is uint temp && temp > 0 && temp < 100)
                    {
                        return temp;
                    }
                }
            }
            catch
            {
                // Storage WMI namespace may not be available
            }
            
            _ssdTempAvailable = false;
            return 0;
        }
        
        /// <summary>
        /// Get battery discharge rate in watts via WMI.
        /// </summary>
        private double GetBatteryDischargeRate()
        {
            if (_batteryMonitoringDisabled || !_batteryDischargeRateSupported) return 0;
            
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT DischargeRate FROM Win32_Battery");
                using var wmiResults6 = searcher.Get();
                foreach (var obj in wmiResults6)
                {
                    using var wmiObject6 = obj;
                    if (obj["DischargeRate"] is uint rate && rate > 0 && rate < 500000)
                    {
                        // DischargeRate is in milliwatts
                        return rate / 1000.0;
                    }
                }
            }
            catch (Exception ex)
            {
                // Some systems/providers do not expose DischargeRate and throw Invalid query every poll.
                if (ex.Message.IndexOf("Invalid query", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _batteryDischargeRateSupported = false;
                    _logging?.Info($"[WmiBiosMonitor] {nameof(GetBatteryDischargeRate)} unavailable on this system (Invalid query) — disabling discharge-rate polling");
                    return 0;
                }

                var now = DateTime.UtcNow;
                if (now - _lastBatteryDischargeRateWarnAt >= BatteryDischargeRateWarnInterval)
                {
                    if (_suppressedBatteryDischargeRateWarnCount > 0)
                    {
                        _logging?.Warn($"[WmiBiosMonitor] {nameof(GetBatteryDischargeRate)} failed: {ex.Message} (suppressed {_suppressedBatteryDischargeRateWarnCount} repeats)");
                        _suppressedBatteryDischargeRateWarnCount = 0;
                    }
                    else
                    {
                        _logging?.Warn($"[WmiBiosMonitor] {nameof(GetBatteryDischargeRate)} failed: {ex.Message}");
                    }

                    _lastBatteryDischargeRateWarnAt = now;
                }
                else
                {
                    _suppressedBatteryDischargeRateWarnCount++;
                }
            }
            return 0;
        }
        
        /// <summary>
        /// Get CPU temperature from ACPI thermal zone via WMI.
        /// Returns temperature in °C with ~0.1°C precision (vs WMI BIOS integer-only).
        /// MSAcpi_ThermalZoneTemperature reports CurrentTemperature in tenths of Kelvin.
        /// </summary>
        private bool _acpiZoneConfirmed = true;

        /// <summary>
        /// 5.0.1 (GitHub #249): on 8E5F the CPU zone could not be identified, the "hottest zone" guess
        /// (THRM_0) read 87-96 C at idle against 77 C from LibreHardwareMonitor, took CPU authority and
        /// tripped thermal protection. An unconfirmed zone now only supplies the CPU temperature when no
        /// other source supplied one this poll (the LibreHardwareMonitor fallback still runs after it).
        /// </summary>
        // 5.0.5 (GitHub #286, 8C77; also #279 8BBE, #282 8E5F): TZ00 reads 27.9 C while the CPU sensor reads
        // 55-79 C. Each time the backup read timed out, the zone took CPU authority back and froze the reading.
        // A zone the CPU sensor shows to be this far below, this many times running, is left out for the session.
        internal const double AcpiColdRejectionMarginC = 20.0;
        internal const int AcpiColdRejectionsBeforeExclusion = 3;
        private int _acpiColdRejections;
        private bool _acpiZoneExcludedForSession;

        // A zone that stays below 40 C through two minutes of real CPU load is not the CPU, even when no other
        // sensor answered to compare it with (the cold-rejection rule above needs one). Same rule as Ohman 1.4.x.
        internal const double AcpiUnderLoadColdC = 40.0;
        internal const double AcpiUnderLoadMinCpuLoadPercent = 50.0;
        internal static readonly TimeSpan AcpiUnderLoadWindow = TimeSpan.FromMinutes(2);
        private DateTime _acpiColdUnderLoadSince = DateTime.MinValue;

        internal static bool IsAcpiZoneColdUnderLoad(double acpiTempC, double cpuLoadPercent) =>
            acpiTempC > 0 && acpiTempC < AcpiUnderLoadColdC && cpuLoadPercent >= AcpiUnderLoadMinCpuLoadPercent;

        private bool AcpiZoneStayedColdUnderLoad(double acpiTempC, DateTime nowUtc)
        {
            if (!IsAcpiZoneColdUnderLoad(acpiTempC, _cachedCpuLoad))
            {
                _acpiColdUnderLoadSince = DateTime.MinValue;
                return false;
            }
            if (_acpiColdUnderLoadSince == DateTime.MinValue)
                _acpiColdUnderLoadSince = nowUtc;
            return nowUtc - _acpiColdUnderLoadSince >= AcpiUnderLoadWindow;
        }

        internal static bool IsAcpiZoneFarTooCold(double acpiTempC, double cpuSensorTempC) =>
            acpiTempC > 0 && cpuSensorTempC - acpiTempC >= AcpiColdRejectionMarginC;

        internal static bool AcpiZoneMayTakeCpuAuthority(bool zoneConfirmed, double otherCpuTempC) =>
            zoneConfirmed || otherCpuTempC <= 0;

        private double GetAcpiCpuTemperature()
        {
            try
            {
                var zones = ReadAcpiZones();

                var selection = SelectCpuThermalZone(zones, _cpuThermalZoneInstance);
                _cpuThermalZoneInstance = selection.LatchedInstance;
                _acpiZoneConfirmed = selection.IsConfirmed || zones.Count <= 1;

                if (zones.Count > 1)
                {
                    LogAcpiZoneSelection(zones, selection);
                }

                return selection.SelectedInstance != null ? selection.TempC : 0;
            }
            catch
            {
                _acpiThermalAvailable = false;
                return 0;
            }
        }

        /// <summary>
        /// Raw ACPI thermal zone enumeration, shared by the live GetAcpiCpuTemperature() poll and
        /// by GetCpuTemperatureSourceComparisonAsync()'s read-only snapshot. Pure WMI read, no
        /// state touched — callers decide separately whether/how to update _cpuThermalZoneInstance.
        /// </summary>
        private static List<AcpiZoneReading> ReadAcpiZones()
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                @"root\wmi",
                "SELECT CurrentTemperature, InstanceName FROM MSAcpi_ThermalZoneTemperature");

            var zones = new List<AcpiZoneReading>();
            using var wmiResults7 = searcher.Get();
            foreach (System.Management.ManagementObject obj in wmiResults7)
            {
                using var wmiObject7 = obj;
                if (obj["CurrentTemperature"] is uint rawTemp && rawTemp > 0)
                {
                    // Convert from tenths of Kelvin to Celsius
                    // Round to 1 decimal to avoid IEEE 754 float noise (e.g. 97.05000000000001)
                    double tempC = Math.Round((rawTemp / 10.0) - 273.15, 1);

                    if (tempC > 0 && tempC < 110)
                    {
                        var instanceName = obj["InstanceName"]?.ToString();
                        if (!string.IsNullOrEmpty(instanceName))
                        {
                            zones.Add(new AcpiZoneReading(instanceName, tempC));
                        }
                    }
                }
            }

            return zones;
        }

        /// <summary>
        /// One-shot, read-only comparison of every CPU temperature source, for the guided "does
        /// this temperature look right?" diagnostic. Deliberately does not touch _cachedCpuTemp,
        /// _cpuThermalZoneInstance, or any other live monitoring state — this must be safe to call
        /// from a UI button without racing or perturbing the background monitor loop that owns
        /// those fields (SelectCpuThermalZone is called with latchedInstance: null here, never
        /// with the shared _cpuThermalZoneInstance).
        /// </summary>
        public async Task<CpuTemperatureSourceComparison> GetCpuTemperatureSourceComparisonAsync()
        {
            double? wmiBiosTemp = null;
            try
            {
                if (_wmiBios.IsAvailable)
                {
                    var temps = _wmiBios.GetBothTemperatures();
                    if (temps.HasValue)
                    {
                        wmiBiosTemp = temps.Value.cpuTemp;
                    }
                }
            }
            catch
            {
                // WMI BIOS unavailable on this system — leave wmiBiosTemp null.
            }

            double? acpiTemp = null;
            string? acpiZoneName = null;
            try
            {
                var zones = ReadAcpiZones();
                var selection = SelectCpuThermalZone(zones, latchedInstance: null);
                if (selection.SelectedInstance != null)
                {
                    acpiTemp = selection.TempC;
                    acpiZoneName = selection.SelectedInstance;
                }
            }
            catch
            {
                // ACPI thermal zones unavailable on this system — leave acpiTemp null.
            }

            double? lhmTemp = null;
            try
            {
                var fallbackMonitor = EnsureTempFallbackMonitor();
                if (fallbackMonitor != null)
                {
                    var candidate = await Task.Run(() => fallbackMonitor.GetCpuTemperature());
                    if (candidate > 0 && candidate < 110)
                    {
                        lhmTemp = candidate;
                    }
                }
            }
            catch
            {
                // LHM fallback unavailable — leave lhmTemp null.
            }

            return new CpuTemperatureSourceComparison
            {
                WmiBiosTempC = wmiBiosTemp,
                AcpiTempC = acpiTemp,
                AcpiZoneName = acpiZoneName,
                LhmTempC = lhmTemp,
                CurrentAuthoritySource = _cpuTemperatureAuthoritySource,
                CurrentAuthorityReason = _cpuTemperatureAuthorityReason
            };
        }

        internal readonly struct AcpiZoneReading
        {
            public AcpiZoneReading(string instanceName, double tempC)
            {
                InstanceName = instanceName;
                TempC = tempC;
            }

            public string InstanceName { get; }
            public double TempC { get; }
        }

        internal readonly struct AcpiZoneSelection
        {
            public AcpiZoneSelection(string? selectedInstance, double tempC, string? latchedInstance, bool isConfirmed)
            {
                SelectedInstance = selectedInstance;
                TempC = tempC;
                LatchedInstance = latchedInstance;
                IsConfirmed = isConfirmed;
            }

            public string? SelectedInstance { get; }
            public double TempC { get; }

            /// <summary>
            /// The instance name to remember for next poll, or null to forget any prior latch.
            /// Only ever non-null when the selection is <see cref="IsConfirmed"/> — an ambiguous
            /// "hottest of several unnamed zones" guess is deliberately never persisted, so the
            /// next poll re-evaluates from scratch instead of getting stuck on a first guess.
            /// </summary>
            public string? LatchedInstance { get; }

            /// <summary>
            /// True when the zone was identified with confidence (the only zone present, a name
            /// match, or a previously name-matched zone still present). False when it was picked
            /// via the ambiguous-fallback heuristic below.
            /// </summary>
            public bool IsConfirmed { get; }
        }

        /// <summary>
        /// Whether a new ACPI CPU-zone reading should be trusted as authoritative, given the
        /// currently-cached CPU temperature and whether this zone was previously flagged frozen.
        /// Pure/static so the decision is unit-testable without a live WMI namespace.
        ///
        /// The bug this replaces (GitHub #198, board 8BBE): once <paramref name="isFrozen"/> was
        /// set, outlier rejection was disabled entirely for as long as it stayed set, with no check
        /// that the new reading had actually changed from the one that triggered the freeze
        /// warning. A zone stuck at a fixed value (confirmed on a real session log: ACPI pinned at
        /// 27.9°C for an entire session while LibreHardwareMonitor tracked real load at 56-95°C)
        /// sailed through that bypass every poll, won authority, lost it a couple of readings later
        /// to the separate WMI/fallback-mismatch check, and won it right back the very next poll —
        /// an unbounded flip-flop between a frozen wrong value and a real one. Since thermal
        /// protection reacts to whichever value is briefly authoritative, this is what reads to a
        /// user as both "wildly fluctuating temperature" and fan behavior that won't settle down.
        ///
        /// The bypass is still needed — a genuinely-recovered sensor must be believed without
        /// waiting through a full outlier-rejection cycle — so it now only applies to a reading
        /// that has actually moved since the one that triggered the freeze warning. A repeat of the
        /// exact stuck value is held to the ordinary outlier check like any other tick, so a
        /// proven-frozen zone can never re-win authority by repeating the value that proved it
        /// frozen in the first place.
        /// </summary>
        internal static bool ShouldAcceptAcpiCpuReading(
            double acpiTemp,
            double cachedCpuTemp,
            bool isFrozen,
            double lastAcpiReading,
            double maxDeltaFromCached)
        {
            if (cachedCpuTemp <= 0)
            {
                return true;
            }

            var isUnchangedFrozenValue = isFrozen && Math.Abs(acpiTemp - lastAcpiReading) < 0.1;
            var outlierRejectionApplies = !isFrozen || isUnchangedFrozenValue;

            // Reading cooler is the unsafe direction: it lowers fan curves and hides heat from thermal
            // protection. Victus 16-r0xxx boards (8BBE #198/#279, 8BC2 #227) name a skin zone TZ00 that
            // sits at 27.9 C; at idle it was within 18 C of the WMI reading and took CPU authority.
            return !outlierRejectionApplies ||
                   (acpiTemp >= cachedCpuTemp - MaxAcpiCoolerThanCachedC &&
                    acpiTemp <= cachedCpuTemp + maxDeltaFromCached);
        }

        internal const double MaxAcpiCoolerThanCachedC = 10.0;

        // Real HP ACPI thermal zone names vary by board and are not a documented contract, but
        // these substrings have shown up identifying the CPU zone across multiple models.
        private static readonly string[] CpuZoneNameHints = { "CPU", "CPUZ", "TZ00" };

        /// <summary>
        /// Picks which ACPI thermal zone represents the CPU. Pure/static so the selection logic
        /// itself is unit-testable without a live WMI namespace.
        ///
        /// The bug this replaces: the previous version always started from "the first zone
        /// enumerated wins, permanently, unless a later zone's name matches a CPU hint." WMI
        /// enumeration order is not a naming contract, and on multi-zone boards the first zone is
        /// often a skin/chassis/ambient sensor — a real field report showed the CPU displayed at
        /// ~36°C while the package was over 80°C, because that ambient zone got latched at
        /// startup and nothing ever displaced it (no later zone happened to contain "CPU").
        /// </summary>
        internal static AcpiZoneSelection SelectCpuThermalZone(
            IReadOnlyList<AcpiZoneReading> zones,
            string? latchedInstance)
        {
            if (zones.Count == 0)
            {
                return new AcpiZoneSelection(null, 0, null, isConfirmed: false);
            }

            if (zones.Count == 1)
            {
                var only = zones[0];
                return new AcpiZoneSelection(only.InstanceName, only.TempC, only.InstanceName, isConfirmed: true);
            }

            if (latchedInstance != null)
            {
                foreach (var zone in zones)
                {
                    if (zone.InstanceName == latchedInstance)
                    {
                        return new AcpiZoneSelection(zone.InstanceName, zone.TempC, zone.InstanceName, isConfirmed: true);
                    }
                }
                // The previously-confirmed zone didn't appear this poll (e.g. a transient WMI
                // enumeration gap) — fall through and re-evaluate from scratch rather than
                // silently keeping the stale name for a future poll where it might reappear.
            }

            foreach (var zone in zones)
            {
                foreach (var hint in CpuZoneNameHints)
                {
                    if (zone.InstanceName.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    {
                        return new AcpiZoneSelection(zone.InstanceName, zone.TempC, zone.InstanceName, isConfirmed: true);
                    }
                }
            }

            // No zone's name confidently identifies it as the CPU. The CPU is the one component
            // here virtually guaranteed to run hottest under real load, so among genuinely
            // ambiguous zones the hottest reading is a much safer guess than "first index" — it
            // can be wrong on a fully idle machine with no load-bearing zone at all, but it can
            // never systematically report a hot CPU as a cool chassis sensor the way the old
            // first-wins logic did. Deliberately not latched (LatchedInstance stays null): every
            // poll re-evaluates fresh until a confident name match appears.
            var hottest = zones[0];
            for (int i = 1; i < zones.Count; i++)
            {
                if (zones[i].TempC > hottest.TempC)
                {
                    hottest = zones[i];
                }
            }
            return new AcpiZoneSelection(hottest.InstanceName, hottest.TempC, null, isConfirmed: false);
        }

        private void LogAcpiZoneSelection(List<AcpiZoneReading> zones, AcpiZoneSelection selection)
        {
            if (selection.SelectedInstance == _lastLoggedAcpiZoneInstance)
            {
                return;
            }

            _lastLoggedAcpiZoneInstance = selection.SelectedInstance;
            var zoneSummary = string.Join(", ", zones.Select(z => $"{z.InstanceName}={z.TempC:F1}°C"));
            var confidence = selection.IsConfirmed ? "confirmed" : "ambiguous, using hottest reading";
            _logging?.Info($"[WmiBiosMonitor] ACPI CPU thermal zone: {selection.SelectedInstance} ({confidence}) — all zones this poll: [{zoneSummary}]");
        }
        
        /// <summary>
        /// Get CPU current clock speed in MHz via WMI Win32_Processor.
        /// </summary>
        private static double GetCpuCurrentClockMhz()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT CurrentClockSpeed FROM Win32_Processor");
                using var wmiResults8 = searcher.Get();
                foreach (var obj in wmiResults8)
                {
                    using var wmiObject8 = obj;
                    if (obj["CurrentClockSpeed"] is uint clockMhz && clockMhz > 0)
                    {
                        return clockMhz;
                    }
                }
            }
            catch
            {
                // WMI query failed — return safe default; static method has no access to instance logger
            }
            return 0;
        }
        
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _updateGate.Dispose();
            _wmiBios.Dispose();
            _cpuPerfCounter?.Dispose();
            _tempFallbackMonitor?.Dispose();
        }
    }
}
