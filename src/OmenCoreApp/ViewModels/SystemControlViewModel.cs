using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using OmenCore.Hardware;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Utils;

namespace OmenCore.ViewModels
{
    public class SystemControlViewModel : ViewModelBase
    {
        private readonly UndervoltService _undervoltService;
        private readonly PerformanceModeService _performanceModeService;
        private readonly LoggingService _logging;
        private readonly ConfigurationService _configService;

        /// <summary>
        /// GPU mode switching, display overdrive, the OMEN cleanup wizard, and manual restore-point
        /// creation - extracted into their own sub-VM since none of them touch the fan/EC/undervolt/
        /// GPU-OC write paths the rest of this class is built around.
        /// </summary>
        public SystemMaintenanceViewModel Maintenance { get; }
        public NvidiaPowerViewModel NvidiaPower { get; }

        // Read once and cached: how the last session ended cannot change while this one is running,
        // and the answer gates an unattended overclock reapply that happens seconds after launch.
        private LastShutdownState? _lastShutdownStateCache;
        private LastShutdownState _lastShutdownState =>
            _lastShutdownStateCache ??= new LastShutdownProbe(_logging).Read();
        private readonly HpWmiBios? _wmiBios;
        private readonly OghServiceProxy? _oghProxy;
        private readonly SystemInfoService? _systemInfoService;
        private readonly NvapiService? _nvapiService;
        private readonly AmdGpuService? _amdGpuService;
        private readonly FanService? _fanService;
        private readonly HardwareMonitoringService? _hardwareMonitoringService;
        private IMsrAccess? _msrAccess;
        private readonly IEcAccess? _ecAccess;
        private readonly RuntimeEcOperationCoordinator _ecOperationCoordinator;
        private EdpThrottlingMitigationService? _edpMitigationService;

        private PerformanceMode? _selectedPerformanceMode;
        private UndervoltStatus _undervoltStatus = UndervoltStatus.CreateUnknown();
        private double _requestedCoreOffset;
        private double _requestedCacheOffset;
        private bool _respectExternalUndervolt = true;
        private bool _enablePerCoreUndervolt;
        private int?[]? _requestedPerCoreOffsets;
        private string _undervoltLastActionText = "No recent undervolt action";
        private System.Windows.Media.Brush _undervoltLastActionColor = System.Windows.Media.Brushes.Gray;
        private CancellationTokenSource? _gpuOcTestCancellation;
        private GpuOcSnapshot? _gpuOcTestSnapshot;
        private int _gpuOcTestCountdownSeconds;
        private bool _gpuOcTestPending;
        private string _gpuOcTestStatusText = "Test Apply runs tuning temporarily and reverts automatically unless you keep it.";
        private CancellationTokenSource? _cpuUndervoltTestCancellation;
        private (double CoreMv, double CacheMv)? _cpuUndervoltTestSnapshot;
        private bool _cpuUndervoltTestPending;
        private int _cpuUndervoltTestCountdownSeconds;
        private string _cpuUndervoltTestStatusText = "Test Apply runs the undervolt temporarily and reverts automatically unless you keep it.";

        public ObservableCollection<PerformanceMode> PerformanceModes { get; } = new();

        // True from startup until something actually applies a mode, when the saved mode was
        // pre-selected for the picker but startup performance restore was disabled, so firmware
        // is still on its own default. Without this the status label showed the saved mode
        // ("Performance") while every runtime-confirmed surface showed "Default" (GitHub #199).
        private bool _savedModeNotAppliedAtStartup;

        public PerformanceMode? SelectedPerformanceMode
        {
            get => _selectedPerformanceMode;
            set
            {
                if (_selectedPerformanceMode != value)
                {
                    _selectedPerformanceMode = value;
                    _savedModeNotAppliedAtStartup = false;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CurrentPerformanceModeName));  // Notify sidebar to update
                    OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
                    OnPropertyChanged(nameof(PerformanceModeVisualState));
                    OnPropertyChanged(nameof(PerformanceModeVisualLabel));
                    OnPropertyChanged(nameof(IsQuietMode));
                    OnPropertyChanged(nameof(IsBalancedMode));
                    OnPropertyChanged(nameof(IsPerformanceMode));
                    OnPropertyChanged(nameof(SelectedPerformanceModeEffectsSummary));
                    
                    // Auto-save selected performance mode to config
                    if (value != null)
                    {
                        SavePerformanceModeToConfig(value.Name);
                    }
                }
            }
        }

        public UndervoltStatus UndervoltStatus
        {
            get => _undervoltStatus;
            private set
            {
                _undervoltStatus = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UndervoltStatusText));
                OnPropertyChanged(nameof(UndervoltStatusSummary));
                OnPropertyChanged(nameof(UndervoltRequestedChipText));
                OnPropertyChanged(nameof(UndervoltConfirmedChipText));
                OnPropertyChanged(nameof(UndervoltStateLabel));
                OnPropertyChanged(nameof(UndervoltStateIconGlyph));
                OnPropertyChanged(nameof(UndervoltStateIconBrush));
                OnPropertyChanged(nameof(TuningDiagnosticsCompactSummary));
                OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
                (ApplyUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        public double RequestedCoreOffset
        {
            get => _requestedCoreOffset;
            set
            {
                var clamped = TuningGuardrails.ClampCpuUndervoltMv(value, IsAmdCpu);
                if (_requestedCoreOffset != clamped)
                {
                    _requestedCoreOffset = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(UndervoltStatusText));
                    OnPropertyChanged(nameof(UndervoltRequestedChipText));
                    OnPropertyChanged(nameof(UndervoltStateLabel));
                    OnPropertyChanged(nameof(UndervoltStateIconGlyph));
                    OnPropertyChanged(nameof(UndervoltStateIconBrush));
                }
            }
        }

        public double RequestedCacheOffset
        {
            get => _requestedCacheOffset;
            set
            {
                var clamped = TuningGuardrails.ClampCpuUndervoltMv(value, IsAmdCpu);
                if (_requestedCacheOffset != clamped)
                {
                    _requestedCacheOffset = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(UndervoltStatusText));
                    OnPropertyChanged(nameof(UndervoltRequestedChipText));
                    OnPropertyChanged(nameof(UndervoltStateLabel));
                    OnPropertyChanged(nameof(UndervoltStateIconGlyph));
                    OnPropertyChanged(nameof(UndervoltStateIconBrush));
                }
            }
        }

        public bool EnablePerCoreUndervolt
        {
            get => _enablePerCoreUndervolt;
            set
            {
                if (_enablePerCoreUndervolt != value)
                {
                    _enablePerCoreUndervolt = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(PerCoreUndervoltVisible));
                    (ApplyUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        public int?[]? RequestedPerCoreOffsets
        {
            get => _requestedPerCoreOffsets;
            set
            {
                if (_requestedPerCoreOffsets != value)
                {
                    _requestedPerCoreOffsets = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool PerCoreUndervoltVisible => EnablePerCoreUndervolt && IsUndervoltSupported;

        public ObservableCollection<PerCoreOffsetViewModel> PerCoreOffsets { get; } = new();

        public bool RespectExternalUndervolt
        {
            get => _respectExternalUndervolt;
            set
            {
                if (_respectExternalUndervolt != value)
                {
                    _respectExternalUndervolt = value;
                    OnPropertyChanged();
                    (ApplyUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        public string UndervoltStatusSummary
        {
            get
            {
                if (UndervoltStatus == null)
                    return "n/a";

                if (UndervoltStatus.HasPerCoreOffsets && UndervoltStatus.CurrentPerCoreOffsetsMv != null)
                {
                    // Safely extract non-null per-core offsets and avoid nullability warnings / empty sequences
                    var values = UndervoltStatus.CurrentPerCoreOffsetsMv.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
                    var activeCores = values.Length;
                    var avgOffset = activeCores > 0 ? values.Average() : 0.0;
                    return $"Per-Core: {activeCores} cores active | Avg {avgOffset:+0;-0;0} mV | {UndervoltSecondChannelLabel} {UndervoltStatus.CurrentCacheOffsetMv:+0;-0;0} mV";
                }
                else
                {
                    return $"Core {UndervoltStatus.CurrentCoreOffsetMv:+0;-0;0} mV | {UndervoltSecondChannelLabel} {UndervoltStatus.CurrentCacheOffsetMv:+0;-0;0} mV";
                }
            }
        }
        
        /// <summary>
        /// Whether undervolting/curve optimizer control is actionable on this system.
        /// </summary>
        public bool IsUndervoltSupported
        {
            get
            {
                if (_undervoltService == null || UndervoltStatus == null)
                {
                    return false;
                }

                if (UndervoltStatus.HasExternalController && RespectExternalUndervolt)
                {
                    return false;
                }

                if (!UndervoltStatus.IsRuntimeReady)
                {
                    return false;
                }

                var reason = (UndervoltStatus.Warning ?? UndervoltStatus.Error ?? string.Empty).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(reason))
                {
                    return true;
                }

                // Treat hard backend/capability failures as unsupported.
                if (reason.Contains("not available") ||
                    reason.Contains("does not support") ||
                    reason.Contains("not yet supported") ||
                    reason.Contains("unsupported") ||
                    reason.Contains("unavailable") ||
                    reason.Contains("service failed to initialize"))
                {
                    return false;
                }

                return true;
            }
        }

        public string UndervoltSectionTitle => IsAmdCpu ? "CPU Curve Optimizer (AMD)" : "CPU Undervolting";

        public string UndervoltActionLabel => IsAmdCpu ? "Apply Curve Optimizer" : "Apply Undervolt";

        public string UndervoltGuidanceText => IsAmdCpu
            ? "AMD uses Curve Optimizer (CO) instead of direct mV offset writes. More negative values are stronger CO undervolt."
            : "Reduce CPU voltage offset to lower temperature and power draw. More negative values apply stronger undervolt.";

        public string UndervoltBackendText
        {
            get
            {
                if (_undervoltService == null)
                {
                    return "Backend: unavailable";
                }

                var provider = _undervoltService.Provider;
                if (provider is AmdUndervoltProvider amd)
                {
                    return $"Backend: AMD Curve Optimizer via {amd.ActiveBackend}";
                }

                if (provider is IntelUndervoltProvider intel)
                {
                    return $"Backend: Intel voltage offset via {intel.ActiveBackend}";
                }

                return $"Backend: {provider.GetType().Name}";
            }
        }

        public string UndervoltLastActionText
        {
            get => _undervoltLastActionText;
            private set
            {
                if (_undervoltLastActionText != value)
                {
                    _undervoltLastActionText = value;
                    OnPropertyChanged();
                }
            }
        }

        public System.Windows.Media.Brush UndervoltLastActionColor
        {
            get => _undervoltLastActionColor;
            private set
            {
                if (_undervoltLastActionColor != value)
                {
                    _undervoltLastActionColor = value;
                    OnPropertyChanged();
                }
            }
        }
        
        /// <summary>
        /// Explanation of why undervolting is not supported on this system.
        /// </summary>
        public string UndervoltNotSupportedReason
        {
            get
            {
                if (_undervoltService == null)
                    return "Undervolt service failed to initialize. This may be due to missing driver files or insufficient permissions.";

                if (!UndervoltStatus.IsRuntimeReady && !string.IsNullOrWhiteSpace(UndervoltStatus.RuntimeBlockReason))
                    return UndervoltStatus.RuntimeBlockReason;
                
                var warning = UndervoltStatus?.Warning;
                if (!string.IsNullOrEmpty(warning))
                    return warning;
                
                // Check CPU type
                var cpuVendor = Hardware.CpuUndervoltProviderFactory.DetectedVendor;
                var cpuName = Hardware.CpuUndervoltProviderFactory.CpuName;
                
                if (cpuVendor == Hardware.CpuUndervoltProviderFactory.CpuVendor.AMD)
                {
                    return $"AMD {cpuName} detected.\n\n" +
                           "AMD Ryzen CPUs use Curve Optimizer (CO) instead of traditional voltage offset undervolting. " +
                           "CO requires specific SMU (System Management Unit) commands that may not be available or working on all models.\n\n" +
                           "Supported: Ryzen 5000+ series with PawnIO driver installed.\n" +
                           "Alternative: Use Ryzen Master or BIOS Curve Optimizer settings.";
                }
                else
                {
                    return $"Intel {cpuName} detected.\n\n" +
                           "CPU voltage control is blocked by Intel's Plundervolt security mitigations (CVE-2019-11157). " +
                           "Most BIOS updates after 2020 lock MSR 0x150 (voltage offset register).\n\n" +
                           "Possible solutions:\n" +
                           "• Check if your BIOS has an option to unlock overclocking/undervolt\n" +
                           "• Some manufacturers provide BIOS updates that re-enable voltage control\n" +
                           "• Use Intel XTU if your system supports it";
                }
            }
        }
        
        public string UndervoltStatusText => TuningStatusFormatter.BuildUndervoltStatusText(
            RequestedCoreOffset,
            RequestedCacheOffset,
            UndervoltStatus,
            IsAmdCpu);
        
        public System.Windows.Media.Brush UndervoltStatusColor => UndervoltStatus?.HasExternalController == true
            ? System.Windows.Media.Brushes.Orange
            : !string.IsNullOrWhiteSpace(UndervoltStatus?.Warning)
                ? System.Windows.Media.Brushes.Gold
            : !string.IsNullOrWhiteSpace(UndervoltStatus?.Error)
                ? System.Windows.Media.Brushes.OrangeRed
            : (UndervoltStatus?.CurrentCoreOffsetMv != 0 || UndervoltStatus?.CurrentCacheOffsetMv != 0)
                ? System.Windows.Media.Brushes.Lime
                : System.Windows.Media.Brushes.Gray;

        /// <summary>
        /// What the second offset channel is called in the UI. The model field behind it is
        /// <c>CacheMv</c> on both vendors, but on AMD it carries the iGPU Curve Optimizer offset,
        /// not a cache offset - see <see cref="AmdUndervoltProvider.ApplyOffsetAsync"/>. Every
        /// user-visible string for that channel goes through here so the two surfaces cannot
        /// drift apart again: the long status line said "iGPU" while these chips said "Cache".
        /// </summary>
        public string UndervoltSecondChannelLabel => IsAmdCpu ? "iGPU" : "Cache";

        /// <summary>Header on the second offset slider. "L3 Cache" is not what AMD writes here.</summary>
        public string UndervoltSecondChannelHeader => IsAmdCpu ? "IGPU OFFSET" : "CACHE OFFSET";

        public string UndervoltSecondChannelSubtitle => IsAmdCpu ? "Radeon graphics" : "L3 Cache";

        public string UndervoltRequestedChipText =>
            $"Requested: Core {RequestedCoreOffset:+0;-0;0} mV | {UndervoltSecondChannelLabel} {RequestedCacheOffset:+0;-0;0} mV";

        public string UndervoltConfirmedChipText => UndervoltStatus == null
            ? "Confirmed: n/a"
            : $"Confirmed: Core {UndervoltStatus.CurrentCoreOffsetMv:+0;-0;0} mV | {UndervoltSecondChannelLabel} {UndervoltStatus.CurrentCacheOffsetMv:+0;-0;0} mV";

        // Set once an apply, test-apply or startup reapply has actually been attempted. A slider that
        // merely sits at a different value than the hardware is a draft, not a failed apply: GitHub
        // #220 saw "Degraded" on a fresh install that had never applied anything, because the shipped
        // default pre-filled -90/-60 mV as "requested" against a live 0/0.
        private bool _undervoltApplyAttempted;

        private bool UndervoltHasMismatch => ComputeUndervoltMismatch(
            UndervoltStatus, RequestedCoreOffset, RequestedCacheOffset,
            _undervoltApplyAttempted || (_configService.Config.Undervolt?.ApplyOnStartup ?? false),
            IsAmdCpu);

        internal static bool ComputeUndervoltMismatch(
            UndervoltStatus? status, double requestedCoreMv, double requestedCacheMv, bool applyAttempted, bool isAmdCpu = false)
        {
            if (status == null || !applyAttempted)
            {
                return false;
            }

            return !TuningStatusFormatter.UndervoltOffsetMatches(status.CurrentCoreOffsetMv, requestedCoreMv, isAmdCpu)
                || !TuningStatusFormatter.UndervoltOffsetMatches(status.CurrentCacheOffsetMv, requestedCacheMv, isAmdCpu);
        }

        public string UndervoltStateLabel
        {
            get
            {
                if (UndervoltStatus?.HasExternalController == true)
                {
                    return "Overwritten";
                }

                if (!IsUndervoltSupported)
                {
                    return "Blocked";
                }

                if (!string.IsNullOrWhiteSpace(UndervoltStatus?.Error))
                {
                    return "Blocked";
                }

                if (UndervoltHasMismatch || !string.IsNullOrWhiteSpace(UndervoltStatus?.Warning))
                {
                    return "Degraded";
                }

                return "Confirmed";
            }
        }

        public string UndervoltStateIconGlyph => UndervoltStateLabel switch
        {
            "Confirmed" => "✓",
            "Degraded" => "!",
            "Blocked" => "■",
            "Overwritten" => "⟳",
            _ => "•"
        };

        public System.Windows.Media.Brush UndervoltStateIconBrush => UndervoltStateLabel switch
        {
            "Confirmed" => System.Windows.Media.Brushes.LimeGreen,
            "Degraded" => System.Windows.Media.Brushes.Gold,
            "Blocked" => System.Windows.Media.Brushes.OrangeRed,
            "Overwritten" => System.Windows.Media.Brushes.Orange,
            _ => System.Windows.Media.Brushes.Gray
        };
        
        // External controller detection properties
        public bool HasExternalUndervoltController => UndervoltStatus?.HasExternalController ?? false;
        
        public string ExternalControllerName => UndervoltStatus?.ExternalController ?? "Unknown";
        
        public string ExternalControllerWarning => UndervoltStatus?.ExternalController switch
        {
            "Intel XTU" => "Intel Extreme Tuning Utility (XTU) is controlling CPU voltage settings. XTU blocks MSR (Model Specific Register) access for other applications, preventing OmenCore from applying undervolts.",
            "ThrottleStop" => "ThrottleStop is running and managing CPU voltage. It may conflict with OmenCore's undervolt settings.",
            "Intel DTT" => "Intel Dynamic Tuning Technology service is active and may be controlling voltage settings.",
            "OMEN Gaming Hub" => "OMEN Gaming Hub is managing CPU settings. While OGH is installed, some voltage controls may be handled by HP's software.",
            "HP OmenCap (DriverStore)" => "OmenCap.exe is running from Windows DriverStore. This HP component persists after OMEN Gaming Hub uninstall and blocks MSR access for undervolting.",
            _ => $"{UndervoltStatus?.ExternalController ?? "An external program"} is controlling CPU voltage settings and may conflict with OmenCore."
        };
        
        public string ExternalControllerHowToFix => UndervoltStatus?.ExternalController switch
        {
            "Intel XTU" => "1. Open Services (Win+R → services.msc)\n" +
                           "2. Find 'Intel(R) Extreme Tuning Utility' service\n" +
                           "3. Right-click → Stop, then set Startup type to 'Disabled'\n" +
                           "4. Optionally uninstall XTU from Control Panel\n" +
                           "5. Restart OmenCore",
            "ThrottleStop" => "1. Close ThrottleStop from the system tray\n" +
                              "2. Disable ThrottleStop's auto-start (uncheck 'Start Minimized')\n" +
                              "3. Restart OmenCore to take over voltage control",
            "Intel DTT" => "1. Open Services (Win+R → services.msc)\n" +
                           "2. Find 'Intel(R) Dynamic Tuning Service'\n" +
                           "3. Stop and disable the service\n" +
                           "4. Note: This may affect Intel thermal management",
            "OMEN Gaming Hub" => "1. Use OmenCore's 'Clean OMEN Gaming Hub' feature in Settings\n" +
                                 "2. Or uninstall OGH from Control Panel → Programs\n" +
                                 "3. Restart your computer after removal",
            "HP OmenCap (DriverStore)" => "OmenCap persists in Windows DriverStore after OGH uninstall:\n" +
                                          "1. Open Admin Command Prompt\n" +
                                          "2. Run: pnputil /enum-drivers | findstr /i omen\n" +
                                          "3. Note the oem##.inf for hpomencustomcapcomp\n" +
                                          "4. Run: pnputil /delete-driver oem##.inf /force\n" +
                                          "5. Reboot your computer\n" +
                                          "6. This fully removes HP's hardware access component",
            _ => "Close or disable the external application, then restart OmenCore."
        };

        // CPU Vendor Properties (for UI display)
        private string _cpuVendor = "Intel";
        public string CpuVendor
        {
            get => _cpuVendor;
            private set { _cpuVendor = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIntelCpu)); OnPropertyChanged(nameof(IsAmdCpu)); }
        }
        
        private string _cpuDisplayName = "CPU";
        public string CpuDisplayName
        {
            get => _cpuDisplayName;
            private set { _cpuDisplayName = value; OnPropertyChanged(); }
        }
        
        public bool IsIntelCpu => CpuVendor == "Intel";
        
        // AMD Power Control Properties
        private bool _isAmdCpu;
        public bool IsAmdCpu
        {
            get => _isAmdCpu;
            private set
            {
                _isAmdCpu = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AmdPowerLimitsAvailable));
                OnPropertyChanged(nameof(ShowAmdPowerUnavailableMessage));
                OnPropertyChanged(nameof(AmdPowerLimitsStatus));
                OnPropertyChanged(nameof(NoTuningAvailable));

                // The second offset channel is a cache offset on Intel and the iGPU Curve Optimizer
                // offset on AMD, so every label for it changes with the vendor.
                OnPropertyChanged(nameof(UndervoltSecondChannelLabel));
                OnPropertyChanged(nameof(UndervoltSecondChannelHeader));
                OnPropertyChanged(nameof(UndervoltSecondChannelSubtitle));
                OnPropertyChanged(nameof(UndervoltRequestedChipText));
                OnPropertyChanged(nameof(UndervoltConfirmedChipText));
                OnPropertyChanged(nameof(UndervoltStatusSummary));
            }
        }

        /// <summary>
        /// Top of the STAPM slider, in watts. Comes from the detected silicon rather than being
        /// fixed at 54: on a Strix Point part the firmware's own stock limit is already 45 W, so
        /// a 54 W ceiling left the control with barely any range above stock.
        /// </summary>
        public uint AmdStapmLimitMaxWatts => Hardware.RyzenControl.GetMaxPowerLimitMw() / 1000;

        /// <summary>Bottom of the STAPM slider, in watts.</summary>
        public uint AmdStapmLimitMinWatts => 15;

        private uint _amdStapmLimitWatts = 25;
        public uint AmdStapmLimitWatts
        {
            get => _amdStapmLimitWatts;
            set
            {
                if (_amdStapmLimitWatts != value)
                {
                    _amdStapmLimitWatts = Math.Clamp(value, AmdStapmLimitMinWatts, AmdStapmLimitMaxWatts);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AmdStapmLimitText));
                }
            }
        }

        public string AmdStapmLimitText => $"{AmdStapmLimitWatts}W";

        private uint _amdTempLimitC = 95;
        public uint AmdTempLimitC
        {
            get => _amdTempLimitC;
            set
            {
                if (_amdTempLimitC != value)
                {
                    _amdTempLimitC = Math.Clamp(value, 75u, 105u);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AmdTempLimitText));
                }
            }
        }

        public string AmdTempLimitText => $"{AmdTempLimitC}°C";

        private AmdPowerLimitReadback? _amdLimitReadback;
        private string _amdLimitReadbackUnavailableReason =
            "Not read yet - press Refresh to ask the SMU what it is running.";

        /// <summary>
        /// True once the SMU's own power table has been read. Everything else on this row is
        /// meaningless until it is, which is why the UI binds visibility to it rather than
        /// showing zeroes.
        /// </summary>
        public bool AmdLimitReadbackAvailable => _amdLimitReadback != null;

        public bool ShowAmdLimitReadbackUnavailable => !AmdLimitReadbackAvailable;

        public string AmdLimitReadbackUnavailableText => _amdLimitReadbackUnavailableReason;

        /// <summary>
        /// The four limits as the SMU reports them. Not what was requested - the whole reason
        /// this exists is that those two can differ and used to be indistinguishable.
        /// </summary>
        public string AmdLimitReadbackText
        {
            get
            {
                if (_amdLimitReadback is not AmdPowerLimitReadback r) return string.Empty;
                return $"STAPM {r.StapmWatts:F1} W  ·  Fast {r.FastWatts:F1} W  ·  " +
                       $"Slow {r.SlowWatts:F1} W  ·  APU {r.ApuSlowWatts:F1} W";
            }
        }

        public string AmdLimitReadbackSourceText =>
            _amdLimitReadback is AmdPowerLimitReadback r
                ? $"Read from the SMU power table (version 0x{r.TableVersion:X})."
                : string.Empty;

        /// <summary>
        /// Whether the slider's value and the silicon agree. A whole watt of tolerance because
        /// the slider is in watts and the table is a float.
        /// </summary>
        public bool AmdLimitReadbackDiffersFromRequest =>
            _amdLimitReadback is AmdPowerLimitReadback r &&
            Math.Abs(r.StapmWatts - AmdStapmLimitWatts) > 1.0;

        public string AmdLimitReadbackMismatchText =>
            _amdLimitReadback is AmdPowerLimitReadback r && AmdLimitReadbackDiffersFromRequest
                ? $"The slider asks for {AmdStapmLimitWatts} W but the SMU is running " +
                  $"{r.StapmWatts:F1} W. Press Apply, or check that another tool is not " +
                  "re-asserting a limit."
                : string.Empty;

        /// <summary>
        /// Ask the SMU what it is actually enforcing. Read-only: no limit is written on this path.
        /// </summary>
        public void RefreshAmdPowerLimitReadback()
        {
            try
            {
                if (_undervoltService?.Provider is not AmdUndervoltProvider amdProvider)
                {
                    _amdLimitReadback = null;
                    _amdLimitReadbackUnavailableReason = "No AMD SMU provider on this system.";
                }
                else if (string.Equals(amdProvider.ActiveBackend, "None", StringComparison.OrdinalIgnoreCase))
                {
                    _amdLimitReadback = null;
                    _amdLimitReadbackUnavailableReason =
                        "The SMU backend is unavailable, so the limits cannot be read. Install " +
                        "PawnIO and run OmenCore as administrator.";
                }
                else
                {
                    var readback = amdProvider.ReadPowerLimits();
                    _amdLimitReadback = readback;
                    if (readback == null)
                    {
                        // Say which of the two it is. "Unavailable" covering both a dead SMU and
                        // an unmapped table version is what sent someone chasing a driver problem
                        // that was really just a silicon we have not measured.
                        _amdLimitReadbackUnavailableReason =
                            "This CPU's SMU power table layout has not been identified, so a " +
                            "reading would come from an unknown slot. OmenCore reports nothing " +
                            "rather than a plausible wrong number. A diagnostics export includes the " +
                            "raw table, which is what adding this CPU needs.";
                    }
                }
            }
            catch (Exception ex)
            {
                _amdLimitReadback = null;
                _amdLimitReadbackUnavailableReason = $"The SMU read failed: {ex.Message}";
                _logging.Warn($"AMD power limit readback failed: {ex.Message}");
            }

            OnPropertyChanged(nameof(AmdLimitReadbackAvailable));
            OnPropertyChanged(nameof(ShowAmdLimitReadbackUnavailable));
            OnPropertyChanged(nameof(AmdLimitReadbackUnavailableText));
            OnPropertyChanged(nameof(AmdLimitReadbackText));
            OnPropertyChanged(nameof(AmdLimitReadbackSourceText));
            OnPropertyChanged(nameof(AmdLimitReadbackDiffersFromRequest));
            OnPropertyChanged(nameof(AmdLimitReadbackMismatchText));
        }

        public bool AmdPowerLimitsAvailable =>
            IsAmdCpu &&
            _undervoltService?.Provider is AmdUndervoltProvider amdProvider &&
            !string.Equals(amdProvider.ActiveBackend, "None", StringComparison.OrdinalIgnoreCase) &&
            // An unrecognised family has no validated SMU command set: the firmware refuses every write (#298).
            amdProvider.Family != RyzenFamily.Unknown;

        public bool ShowAmdPowerUnavailableMessage => IsAmdCpu && !AmdPowerLimitsAvailable;

        public string AmdPowerLimitsStatus
        {
            get
            {
                if (!IsAmdCpu)
                {
                    return "AMD Ryzen CPU not detected.";
                }

                if (_undervoltService?.Provider is AmdUndervoltProvider amdProvider)
                {
                    if (string.Equals(amdProvider.ActiveBackend, "None", StringComparison.OrdinalIgnoreCase))
                    {
                        return "AMD SMU backend unavailable. Install PawnIO and run OmenCore as administrator to enable STAPM/Tctl control.";
                    }

                    if (amdProvider.Family == RyzenFamily.Unknown)
                    {
                        return $"STAPM/Tctl control is not available yet for this CPU ({amdProvider.CpuName}): OmenCore does not recognise its family, so it cannot pick safe SMU commands.";
                    }

                    return $"Backend: {amdProvider.ActiveBackend}. STAPM and Tctl writes are available for this Ryzen platform.";
                }

                return "AMD power tuning provider is unavailable on this system.";
            }
        }

        public string PerformanceModeDescription => SelectedPerformanceMode?.Description ?? SelectedPerformanceMode?.Name switch
        {
            "Balanced" => "Normal mode - balanced performance",
            "Performance" => "High performance - maximum GPU wattage",
            "Eco" => "Power saving mode - reduced wattage",
            _ => "Select a performance mode"
        };

        public bool IsFanPerformanceLinked => _configService.Config.LinkFanToPerformanceMode;

        public string FanPerformanceLinkBadgeText => IsFanPerformanceLinked
            ? "Fan linked to performance"
            : "Fan independent";

        public string PerformanceModeFanPolicyHint => IsFanPerformanceLinked
            ? "This mode can also update fan policy because linked mode is enabled."
            : "This mode only changes power/performance behavior. Your current fan preset or custom curve stays active.";

        public bool ShowFanPerformanceInfoBanner => !IsFanPerformanceLinked && !_configService.Config.DismissedFanPerformanceDecouplingNotice;
        
        /// <summary>
        /// Whether EC-level power limit control is available for performance modes.
        /// When false, performance modes only change Windows power plan and fan policy.
        /// </summary>
        public bool PerformanceModeEcControlAvailable => _performanceModeService?.EcPowerControlAvailable ?? false;
        
        /// <summary>
        /// Human-readable description of what controls are available for performance modes.
        /// </summary>
        public string PerformanceModeCapabilities => _performanceModeService?.ControlCapabilityDescription ?? "Windows Power Plan";

        /// <summary>Whether the model database (rather than runtime probing) says this board lacks a feature.</summary>
        public bool CapabilityDeniedByModelDatabase => CapabilityReasons.Any(r =>
            !r.Available && r.Code == CapabilityReasonCode.ModelDatabase);
        
        /// <summary>
        /// Short status message for performance mode capabilities shown in UI.
        /// </summary>
        public string PerformanceModeCapabilityStatus
        {
            get
            {
                if (PerformanceModeEcControlAvailable)
                    return "✓ Full control (Power Plan + Fan + CPU/GPU Limits)";
                
                // Check if this is a Spectre laptop - provide more specific guidance
                var sysInfo = _systemInfoService?.GetSystemInfo();
                if (sysInfo?.IsHpSpectre == true)
                    return "ℹ️ HP Spectre: Power Plan + Fan only (use Intel XTU or ThrottleStop for CPU power limits)";
                
                return "ℹ️ Partial control (Power Plan + Fan only - EC unavailable)";
            }
        }

        public string PerformanceModeVisualState => PerformanceModeEcControlAvailable ? "confirmed" : "degraded";

        public string PerformanceModeVisualLabel => PerformanceModeVisualState == "confirmed"
            ? "Confirmed"
            : "Degraded";

        private double _latestGpuPowerWatts;
        private string _gpuFullPowerText = "Full power • waiting for telemetry";

        public bool IsGpuFullPowerActive => GpuPowerBoostAvailable &&
            (string.Equals(GpuPowerBoostLevel, "Maximum", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(GpuPowerBoostLevel, "Extended", StringComparison.OrdinalIgnoreCase));

        public bool ShowGpuFullPowerPill => _hardwareMonitoringService != null && IsGpuFullPowerActive;

        public string GpuFullPowerText
        {
            get => _gpuFullPowerText;
            private set
            {
                if (_gpuFullPowerText != value)
                {
                    _gpuFullPowerText = value;
                    OnPropertyChanged();
                }
            }
        }
        
        // GPU Power Boost settings (TGP/PPAB control)
        private string _gpuPowerBoostLevel = "Medium";
        public string GpuPowerBoostLevel
        {
            get => _gpuPowerBoostLevel;
            set
            {
                if (_gpuPowerBoostLevel != value)
                {
                    _gpuPowerBoostLevel = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuPowerBoostDescription));
                    OnPropertyChanged(nameof(GpuPowerBoostStatusDescription));
                    OnPropertyChanged(nameof(GpuPowerBoostWattageText));
                    OnPropertyChanged(nameof(IsGpuFullPowerActive));
                    OnPropertyChanged(nameof(ShowGpuFullPowerPill));
                    OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
                    if (IsGpuFullPowerActive)
                    {
                        RefreshGpuPowerPill();
                    }
                    
                    // Update fan service with new GPU power boost level
                    if (_fanService != null)
                    {
                        _fanService.GpuPowerBoostLevel = value;
                    }
                    
                    // Auto-save GPU power boost level to config
                    SaveGpuPowerBoostToConfig();
                }
            }
        }
        
        /// <summary>Power gain (OGH's "Smart Performance Gain"): shown only where the firmware declares a base budget.</summary>
        public bool PowerGainAvailable => _wmiBios?.SupportsPowerGain == true;

        public int[] PowerGainOptions { get; } = Enumerable.Range(0, HpWmiBios.MaxPowerGainWatts + 1).ToArray();

        public string PowerGainBaseText => _wmiBios?.SystemDesign is HpWmiBios.SystemDesignData d
            ? $"Adds up to {HpWmiBios.MaxPowerGainWatts} W to the shared CPU+GPU budget ({d.DefaultCpuPowerLimitWithGpuWatts} W by default), which NVIDIA Dynamic Boost draws from."
            : string.Empty;

        private int _powerGainWatts;
        public int PowerGainWatts
        {
            get => _powerGainWatts;
            set
            {
                if (_powerGainWatts != value)
                {
                    _powerGainWatts = Math.Clamp(value, 0, HpWmiBios.MaxPowerGainWatts);
                    OnPropertyChanged();
                }
            }
        }

        public ICommand ApplyPowerGainCommand { get; private set; } = null!;

        private void ApplyPowerGain()
        {
            if (_wmiBios == null || !_wmiBios.SetPowerGain(PowerGainWatts))
            {
                _logging.Warn($"Power gain +{PowerGainWatts} W was not applied");
                return;
            }

            _configService.Config.PowerGainWatts = PowerGainWatts;
            _configService.Save(_configService.Config);
        }

        private bool _gpuPowerBoostAvailable;
        public bool GpuPowerBoostAvailable
        {
            get => _gpuPowerBoostAvailable;
            private set
            {
                if (_gpuPowerBoostAvailable != value)
                {
                    _gpuPowerBoostAvailable = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsGpuFullPowerActive));
                    OnPropertyChanged(nameof(ShowGpuFullPowerPill));
                    OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
                    OnPropertyChanged(nameof(GpuPowerBoostVisualState));
                    OnPropertyChanged(nameof(GpuPowerBoostVisualLabel));
                }
            }
        }
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Capability reasons (5.0.0, WP-44)
        // Every gated control shows why it is off, in the same words the diagnostics export uses.
        // ═══════════════════════════════════════════════════════════════════════════════════

        private DeviceCapabilities? _capabilities;

        /// <summary>Detected capabilities for this board, set once detection has finished.</summary>
        public DeviceCapabilities? Capabilities
        {
            get => _capabilities;
            set
            {
                _capabilities = value;
                RaiseCapabilityReasonProperties();
            }
        }

        /// <summary>Sets capabilities after detection without forcing the view model to be created early.</summary>
        public void SetCapabilities(DeviceCapabilities? capabilities) => Capabilities = capabilities;

        public IReadOnlyList<CapabilityReason> CapabilityReasons =>
            _capabilities?.CapabilityReasons ?? Array.Empty<CapabilityReason>();

        private string ReasonText(CapabilityFeature feature) =>
            CapabilityReasonResolver.ReasonText(_capabilities, feature);

        public string FanControlReason => ReasonText(CapabilityFeature.FanControl);
        public bool HasFanControlReason => !string.IsNullOrEmpty(FanControlReason);

        public string FanCurveReason => ReasonText(CapabilityFeature.FanCurves);
        public bool HasFanCurveReason => !string.IsNullOrEmpty(FanCurveReason);

        public string IndependentFanCurveReason => ReasonText(CapabilityFeature.IndependentFanCurves);

        public string GpuPowerBoostReason => ReasonText(CapabilityFeature.GpuPowerBoost);
        public bool HasGpuPowerBoostReason => !string.IsNullOrEmpty(GpuPowerBoostReason);

        public string MuxSwitchReason => ReasonText(CapabilityFeature.MuxSwitch);

        public string LightingReason => ReasonText(CapabilityFeature.Lighting);

        public string UndervoltReason => ReasonText(CapabilityFeature.Undervolt);
        public bool HasUndervoltReason => !string.IsNullOrEmpty(UndervoltReason);

        public string PerformanceModesReason => ReasonText(CapabilityFeature.PerformanceModes);

        /// <summary>All unavailable capabilities on one line, for the diagnostics page and reports.</summary>
        public string CapabilityReasonSummary => _capabilities == null
            ? string.Empty
            : string.Join("; ", CapabilityReasons.Where(r => !r.Available).Select(r => $"{r.Feature}: {r.Message}"));

        private void RaiseCapabilityReasonProperties()
        {
            OnPropertyChanged(nameof(Capabilities));
            OnPropertyChanged(nameof(CapabilityReasons));
            OnPropertyChanged(nameof(FanControlReason));
            OnPropertyChanged(nameof(HasFanControlReason));
            OnPropertyChanged(nameof(FanCurveReason));
            OnPropertyChanged(nameof(HasFanCurveReason));
            OnPropertyChanged(nameof(IndependentFanCurveReason));
            OnPropertyChanged(nameof(GpuPowerBoostReason));
            OnPropertyChanged(nameof(HasGpuPowerBoostReason));
            OnPropertyChanged(nameof(MuxSwitchReason));
            OnPropertyChanged(nameof(LightingReason));
            OnPropertyChanged(nameof(UndervoltReason));
            OnPropertyChanged(nameof(HasUndervoltReason));
            OnPropertyChanged(nameof(PerformanceModesReason));
            OnPropertyChanged(nameof(CapabilityReasonSummary));
        }

        private string _gpuPowerPolicyText = "";
        /// <summary>Read-only NVML view of the limit the NVIDIA driver is enforcing (empty when unavailable).</summary>
        public string GpuPowerPolicyText
        {
            get => _gpuPowerPolicyText;
            private set
            {
                if (_gpuPowerPolicyText != value)
                {
                    _gpuPowerPolicyText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuPowerPolicyAvailable));
                }
            }
        }
        public bool GpuPowerPolicyAvailable => !string.IsNullOrEmpty(_gpuPowerPolicyText);

        private void RefreshGpuPowerPolicy() => Task.Run(() =>
        {
            var policy = NvmlPowerPolicy.Read(new GpuPowerStateProbe());
            var text = policy.HasData ? policy.Describe() : "";
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => GpuPowerPolicyText = text);
        });

        private string _gpuPowerBoostStatus = "Detecting...";
        public string GpuPowerBoostStatus
        {
            get => _gpuPowerBoostStatus;
            private set
            {
                if (_gpuPowerBoostStatus != value)
                {
                    _gpuPowerBoostStatus = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuPowerBoostVisualState));
                    OnPropertyChanged(nameof(GpuPowerBoostVisualLabel));
                }
            }
        }

        public string GpuPowerBoostVisualState
        {
            get
            {
                if (!GpuPowerBoostAvailable ||
                    GpuPowerBoostStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) ||
                    GpuPowerBoostStatus.StartsWith("Not supported", StringComparison.OrdinalIgnoreCase) ||
                    GpuPowerBoostStatus.StartsWith("Not available", StringComparison.OrdinalIgnoreCase))
                {
                    return "blocked";
                }

                return GpuPowerBoostStatus.Contains("detected", StringComparison.OrdinalIgnoreCase) ||
                       GpuPowerBoostStatus.Contains("restored", StringComparison.OrdinalIgnoreCase) ||
                       GpuPowerBoostStatus.Contains("applied", StringComparison.OrdinalIgnoreCase)
                    ? "confirmed"
                    : "degraded";
            }
        }

        public string GpuPowerBoostVisualLabel => GpuPowerBoostVisualState switch
        {
            "blocked" => "Blocked",
            "degraded" => "Degraded",
            _ => "Confirmed"
        };
        
        public string GpuPowerBoostDescription => GpuPowerBoostLevel switch
        {
            "Minimum" => "Base TGP only - Lower power, quieter operation, better battery life",
            "Medium" => "Custom TGP enabled - Balanced performance and thermals",
            "Maximum" => "Custom TGP + Dynamic Boost (PPAB) - Maximum GPU wattage (+15W boost)",
            "Extended" => "Extended Boost (PPAB+) - Try if Maximum doesn't reach your GPU's rated TGP (RTX 50-series and up)",
            _ => "Select GPU power level"
        };

        // "EXTRA POWER" badge on the GPU Power Boost card - was previously a hardcoded "+15W",
        // which was wrong for Extended (which HpWmiBios.BuildGpuPowerPayload documents as +25W or
        // more on RTX 4080/5080+). Same per-level delta table CurrentPerformanceModeIndicator
        // already uses below, kept in sync intentionally rather than shared via a helper - two
        // near-identical four-branch switches over a stable, rarely-changed set of levels didn't
        // seem worth a shared method for.
        public string GpuPowerBoostWattageText => GpuPowerBoostLevel switch
        {
            "Maximum" => "+15W",
            "Extended" => "+25W",
            "Medium" => "Custom",
            _ => "+0W"
        };

        public string GpuPowerBoostStatusDescription
        {
            get
            {
                if (!GpuPowerBoostAvailable)
                    return "GPU Power Boost not available on this system";

                var nvapiNote = GpuPowerLimitAvailable ?
                    " (NVAPI power limits available for fine-tuning)" : "";

                return $"{GpuPowerBoostDescription}{nvapiNote}";
            }
        }
        
        public ObservableCollection<string> GpuPowerBoostLevels { get; } = new() { "Minimum", "Medium", "Maximum", "Extended" };

        // GPU Overclocking (NVAPI)
        private int _gpuCoreClockOffset;
        public int GpuCoreClockOffset
        {
            get => _gpuCoreClockOffset;
            set
            {
                if (_gpuCoreClockOffset != value)
                {
                    _gpuCoreClockOffset = Math.Clamp(value, GpuCoreOffsetMin, GpuCoreOffsetMax);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuCoreClockOffsetText));
                    OnPropertyChanged(nameof(GpuOcRequestedChipText));
                    OnPropertyChanged(nameof(GpuOcStateLabel));
                    OnPropertyChanged(nameof(GpuOcStateIconGlyph));
                    OnPropertyChanged(nameof(GpuOcStateIconBrush));
                }
            }
        }

        public string GpuCoreClockOffsetText => GpuCoreClockOffset >= 0 ? $"+{GpuCoreClockOffset} MHz" : $"{GpuCoreClockOffset} MHz";
        public string GpuCoreOffsetRangeText => $"{FormatSignedValue(GpuCoreOffsetMin, "MHz")} to {FormatSignedValue(GpuCoreOffsetMax, "MHz")}";

        private int _gpuMemoryClockOffset;
        public int GpuMemoryClockOffset
        {
            get => _gpuMemoryClockOffset;
            set
            {
                if (_gpuMemoryClockOffset != value)
                {
                    _gpuMemoryClockOffset = Math.Clamp(value, GpuMemoryOffsetMin, GpuMemoryOffsetMax);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuMemoryClockOffsetText));
                    OnPropertyChanged(nameof(GpuOcRequestedChipText));
                    OnPropertyChanged(nameof(GpuOcStateLabel));
                    OnPropertyChanged(nameof(GpuOcStateIconGlyph));
                    OnPropertyChanged(nameof(GpuOcStateIconBrush));
                }
            }
        }

        public string GpuMemoryClockOffsetText => GpuMemoryClockOffset >= 0 ? $"+{GpuMemoryClockOffset} MHz" : $"{GpuMemoryClockOffset} MHz";
        public string GpuMemoryOffsetRangeText => $"{FormatSignedValue(GpuMemoryOffsetMin, "MHz")} to {FormatSignedValue(GpuMemoryOffsetMax, "MHz")}";

        private int _gpuPowerLimitPercent = 100;
        public int GpuPowerLimitPercent
        {
            get => _gpuPowerLimitPercent;
            set
            {
                if (_gpuPowerLimitPercent != value)
                {
                    _gpuPowerLimitPercent = Math.Clamp(value, GpuPowerLimitMin, GpuPowerLimitMax);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuPowerLimitText));
                    OnPropertyChanged(nameof(GpuOcRequestedChipText));
                    OnPropertyChanged(nameof(GpuOcStateLabel));
                    OnPropertyChanged(nameof(GpuOcStateIconGlyph));
                    OnPropertyChanged(nameof(GpuOcStateIconBrush));
                }
            }
        }

        public string GpuPowerLimitText => $"{GpuPowerLimitPercent}%";
        public string GpuPowerLimitRangeText => $"{GpuPowerLimitMin}% to {GpuPowerLimitMax}%";

        public bool IsGpuOcTestPending
        {
            get => _gpuOcTestPending;
            private set
            {
                if (_gpuOcTestPending != value)
                {
                    _gpuOcTestPending = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuOcTestActionText));
                    OnPropertyChanged(nameof(GpuPowerLimitControlEnabled));
                    (TestGpuOcCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                    (ConfirmGpuOcTestCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ApplyGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ResetGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        public int GpuOcTestCountdownSeconds
        {
            get => _gpuOcTestCountdownSeconds;
            private set
            {
                if (_gpuOcTestCountdownSeconds != value)
                {
                    _gpuOcTestCountdownSeconds = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuOcTestActionText));
                }
            }
        }

        public string GpuOcTestStatusText
        {
            get => _gpuOcTestStatusText;
            private set
            {
                if (_gpuOcTestStatusText != value)
                {
                    _gpuOcTestStatusText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string GpuOcTestActionText => IsGpuOcTestPending
            ? $"Test active: auto-revert in {GpuOcTestCountdownSeconds}s unless you press Keep"
            : "Test Apply runs the selected tuning for 30 seconds, then restores the previous GPU state unless you keep it.";

        public bool IsCpuUndervoltTestPending
        {
            get => _cpuUndervoltTestPending;
            private set
            {
                if (_cpuUndervoltTestPending != value)
                {
                    _cpuUndervoltTestPending = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CpuUndervoltTestActionText));
                    (TestUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                    (ConfirmUndervoltTestCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ApplyUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                    (ResetUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        public int CpuUndervoltTestCountdownSeconds
        {
            get => _cpuUndervoltTestCountdownSeconds;
            private set
            {
                if (_cpuUndervoltTestCountdownSeconds != value)
                {
                    _cpuUndervoltTestCountdownSeconds = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CpuUndervoltTestActionText));
                }
            }
        }

        public string CpuUndervoltTestStatusText
        {
            get => _cpuUndervoltTestStatusText;
            private set
            {
                if (_cpuUndervoltTestStatusText != value)
                {
                    _cpuUndervoltTestStatusText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string CpuUndervoltTestActionText => IsCpuUndervoltTestPending
            ? $"Test active: auto-revert in {CpuUndervoltTestCountdownSeconds}s unless you press Keep"
            : "Test Apply runs the undervolt for 30 seconds, then restores the previous CPU voltage unless you keep it.";

        // ---- Tuning conflict report ----
        private TuningConflictReport? _lastTuningConflictReport;
        private bool _startupRecoveryNoticeVisible;
        private string _startupRecoveryNoticeText = string.Empty;
        private string _tuningRollbackStatusText = "Safe rollback has not been run this session.";

        public string TuningConflictBannerText => _lastTuningConflictReport?.BannerText ?? string.Empty;
        public bool TuningConflictBannerVisible => _lastTuningConflictReport?.HasConflicts == true;
        public bool TuningConflictHighRisk => _lastTuningConflictReport?.HasHighRiskConflict == true;

        public string TuningDiagnosticsCompactSummary =>
            $"CPU undervolt: {UndervoltStateLabel}  ·  GPU overclock: {GpuOcStateLabel}  ·  Conflicts: {(TuningConflictBannerVisible ? "detected" : "none")}";

        public string TuningDiagnosticsCompactDetail
        {
            get
            {
                // The rollback status has its own line under this one on the Tuning page; repeating it here printed
                // "Safe rollback has not been run this session" twice.
                var startupRecovery = StartupRecoveryNoticeVisible ? "Startup recovery applied" : "No startup recovery this session";
                var gpuBackend = GpuNvapiAvailable ? "NVIDIA API ready" : "NVIDIA API not available";
                return $"{startupRecovery}  ·  {gpuBackend}";
            }
        }

        public string TuningRollbackStatusText
        {
            get => _tuningRollbackStatusText;
            private set
            {
                if (_tuningRollbackStatusText != value)
                {
                    _tuningRollbackStatusText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
                }
            }
        }

        public bool StartupRecoveryNoticeVisible
        {
            get => _startupRecoveryNoticeVisible;
            private set
            {
                if (_startupRecoveryNoticeVisible != value)
                {
                    _startupRecoveryNoticeVisible = value;
                    OnPropertyChanged();
                }
            }
        }

        public string StartupRecoveryNoticeText
        {
            get => _startupRecoveryNoticeText;
            private set
            {
                if (_startupRecoveryNoticeText != value)
                {
                    _startupRecoveryNoticeText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(TuningDiagnosticsCompactSummary));
                    OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
                }
            }
        }

        /// <summary>
        /// Detail text for each detected tuning conflict (one entry per conflict, including its suggestion).
        /// </summary>
        public IReadOnlyList<string> TuningConflictDetails
        {
            get
            {
                if (_lastTuningConflictReport == null)
                    return Array.Empty<string>();
                return _lastTuningConflictReport.Conflicts
                    .Select(c => $"{c.Title}: {c.Detail}\n  → {c.Suggestion}")
                    .ToList();
            }
        }

        private void SetTuningConflictReport(TuningConflictReport report)
        {
            _lastTuningConflictReport = report;
            OnPropertyChanged(nameof(TuningConflictBannerText));
            OnPropertyChanged(nameof(TuningConflictBannerVisible));
            OnPropertyChanged(nameof(TuningConflictHighRisk));
            OnPropertyChanged(nameof(TuningConflictDetails));
            OnPropertyChanged(nameof(TuningDiagnosticsCompactSummary));
            OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
        }

        private int _gpuVoltageOffsetMv;
        public int GpuVoltageOffsetMv
        {
            get => _gpuVoltageOffsetMv;
            set
            {
                if (_gpuVoltageOffsetMv != value)
                {
                    _gpuVoltageOffsetMv = TuningGuardrails.ClampGpuVoltageOffsetMv(value);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuVoltageOffsetText));
                    OnPropertyChanged(nameof(GpuOcRequestedChipText));
                    OnPropertyChanged(nameof(GpuOcStateLabel));
                    OnPropertyChanged(nameof(GpuOcStateIconGlyph));
                    OnPropertyChanged(nameof(GpuOcStateIconBrush));
                }
            }
        }

        public string GpuVoltageOffsetText => GpuVoltageOffsetMv >= 0 ? $"+{GpuVoltageOffsetMv} mV" : $"{GpuVoltageOffsetMv} mV";

        private bool _gpuOcAvailable;
        public bool GpuOcAvailable
        {
            get => _gpuOcAvailable;
            private set
            {
                if (_gpuOcAvailable != value)
                {
                    _gpuOcAvailable = value;
                    OnPropertyChanged();
                    NotifyGpuOcMetadataChanged();
                    (ApplyGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ResetGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (TestGpuOcCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        private bool _gpuNvapiAvailable;
        public bool GpuNvapiAvailable
        {
            get => _gpuNvapiAvailable;
            private set
            {
                if (_gpuNvapiAvailable != value)
                {
                    _gpuNvapiAvailable = value;
                    OnPropertyChanged();
                    NotifyGpuOcMetadataChanged();
                    (ApplyGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ResetGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (TestGpuOcCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        private bool _gpuPowerLimitAvailable;
        public bool GpuPowerLimitAvailable
        {
            get => _gpuPowerLimitAvailable;
            private set
            {
                if (_gpuPowerLimitAvailable != value)
                {
                    _gpuPowerLimitAvailable = value;
                    OnPropertyChanged();
                    NotifyGpuOcMetadataChanged();
                    (ApplyGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (ResetGpuOcCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    (TestGpuOcCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }
        
        /// <summary>
        /// True when NVAPI is available, power limits are writable, but clock offsets are not supported.
        /// Used to show informational message in UI.
        /// </summary>
        public bool GpuOcNotAvailable => GpuNvapiAvailable && !GpuOcAvailable && GpuPowerLimitAvailable;
        public bool GpuPowerLimitUnavailable => GpuNvapiAvailable && !GpuPowerLimitAvailable;
        public bool GpuPowerLimitControlEnabled => GpuNvapiAvailable && GpuPowerLimitAvailable && !IsGpuOcTestPending;
        public string GpuPowerLimitUnavailableText => "Power limit is locked by this NVIDIA driver or HP firmware path. Core and memory offsets can still be applied when available, but TGP changes must come from firmware/BIOS/OEM controls.";
        public bool GpuExtendedOffsetsAvailable => GpuCoreOffsetMax > 200 || GpuMemoryOffsetMax > 500 || (GpuPowerLimitAvailable && GpuPowerLimitMax > 115);
        public string GpuOcCapabilityBadgeText => GpuPowerLimitUnavailable
            ? GpuOcAvailable ? "Power Locked" : "Locked"
            : GpuOcNotAvailable ? "Power Limit Only" : GpuExtendedOffsetsAvailable ? "Extended Range" : "Detected Range";
        public string GpuOcCapabilityDescription => GpuPowerLimitUnavailable
            ? GpuOcAvailable
                ? "NVAPI clock offsets are available, but power limit writes are locked by the current driver or firmware path."
                : "NVAPI detected the GPU, but both clock offsets and power limit writes are locked by the current driver or firmware path."
            : GpuOcNotAvailable
                ? "This GPU/driver exposes NVAPI power tuning, but clock and voltage offsets remain locked."
                : GpuExtendedOffsetsAvailable
                ? "NVAPI reported a wider-than-default range for this GPU. Values near the top end should be treated as experimental."
                : "This GPU is using the standard laptop-safe NVAPI range. Stability still varies by silicon and BIOS.";
        public string GpuOcDetectedLimitHeadline => string.IsNullOrWhiteSpace(GpuDisplayName)
            ? "Detected GPU tuning limits will appear after initialization."
            : GpuPowerLimitUnavailable
                ? GpuOcAvailable
                    ? $"Detected clock limits for {GpuDisplayName}: Core {GpuCoreOffsetRangeText}, Memory {GpuMemoryOffsetRangeText}. Power limit writes are locked."
                    : $"{GpuDisplayName} was detected, but NVAPI tuning writes are locked by the current driver or firmware path."
            : GpuOcNotAvailable
                ? $"Detected power range for {GpuDisplayName}: {GpuPowerLimitRangeText}. Clock offsets are blocked by the current driver or firmware path."
                : $"Detected limits for {GpuDisplayName}: Core {GpuCoreOffsetRangeText}, Memory {GpuMemoryOffsetRangeText}, Power {GpuPowerLimitRangeText}.";
        public string GpuOcRecommendationText => BuildGpuOcRecommendationText();
        
        /// <summary>
        /// True when no tuning features are available at all.
        /// Used to show "no tuning available" message in Tuning tab.
        /// </summary>
        public bool NoTuningAvailable => !IsUndervoltSupported && !TccStatus.IsSupported && !GpuNvapiAvailable && !GpuAmdAvailable && !GpuPowerBoostAvailable && !CpuPowerLimitsAvailable && !AmdPowerLimitsAvailable;

        // GPU Vendor detection and info
        private string _gpuVendor = "Unknown";
        public string GpuVendor
        {
            get => _gpuVendor;
            private set
            {
                if (_gpuVendor != value)
                {
                    _gpuVendor = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsNvidiaGpu));
                    OnPropertyChanged(nameof(IsAmdGpu));
                    OnPropertyChanged(nameof(GpuOcSectionVisible));
                }
            }
        }
        
        public bool IsNvidiaGpu => GpuVendor == "NVIDIA";
        public bool IsAmdGpu => GpuVendor == "AMD";
        public bool GpuOcSectionVisible => GpuNvapiAvailable || GpuAmdAvailable;
        
        private string _gpuDriverVersion = "";
        public string GpuDriverVersion
        {
            get => _gpuDriverVersion;
            private set
            {
                if (_gpuDriverVersion != value)
                {
                    _gpuDriverVersion = value;
                    OnPropertyChanged();
                }
            }
        }
        
        private string _gpuDisplayName = "";
        public string GpuDisplayName
        {
            get => _gpuDisplayName;
            private set
            {
                if (_gpuDisplayName != value)
                {
                    _gpuDisplayName = value;
                    OnPropertyChanged();
                    NotifyGpuOcMetadataChanged();
                }
            }
        }
        
        private bool _gpuAmdAvailable;
        public bool GpuAmdAvailable
        {
            get => _gpuAmdAvailable;
            private set
            {
                if (_gpuAmdAvailable != value)
                {
                    _gpuAmdAvailable = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuOcSectionVisible));
                }
            }
        }

        // AMD GPU OC properties
        private int _amdCoreClockOffset;
        public int AmdCoreClockOffset
        {
            get => _amdCoreClockOffset;
            set { if (_amdCoreClockOffset != value) { _amdCoreClockOffset = value; OnPropertyChanged(); } }
        }

        private int _amdMemoryClockOffset;
        public int AmdMemoryClockOffset
        {
            get => _amdMemoryClockOffset;
            set { if (_amdMemoryClockOffset != value) { _amdMemoryClockOffset = value; OnPropertyChanged(); } }
        }

        private int _amdPowerLimitPercent;
        public int AmdPowerLimitPercent
        {
            get => _amdPowerLimitPercent;
            set { if (_amdPowerLimitPercent != value) { _amdPowerLimitPercent = value; OnPropertyChanged(); } }
        }

        public ICommand ApplyAmdGpuOcCommand { get; private set; } = null!;
        public ICommand ResetAmdGpuCommand { get; private set; } = null!;

        private string _gpuOcStatus = "Not available";
        public string GpuOcStatus
        {
            get => _gpuOcStatus;
            private set
            {
                if (_gpuOcStatus != value)
                {
                    _gpuOcStatus = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GpuOcConfirmedChipText));
                    OnPropertyChanged(nameof(GpuOcStateLabel));
                    OnPropertyChanged(nameof(GpuOcStateIconGlyph));
                    OnPropertyChanged(nameof(GpuOcStateIconBrush));
                    OnPropertyChanged(nameof(TuningDiagnosticsCompactSummary));
                    OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
                }
            }
        }

        public string GpuOcRequestedChipText =>
            $"Requested: Core {GpuCoreClockOffset:+0;-0;0} MHz | Memory {GpuMemoryClockOffset:+0;-0;0} MHz | Power {GpuPowerLimitPercent}% | Voltage {GpuVoltageOffsetMv:+0;-0;0} mV";

        public string GpuOcConfirmedChipText
        {
            get
            {
                if (_nvapiService == null || !GpuNvapiAvailable)
                {
                    return "Confirmed: n/a";
                }

                return $"Confirmed: Core {_nvapiService.CoreClockOffsetMHz:+0;-0;0} MHz | Memory {_nvapiService.MemoryClockOffsetMHz:+0;-0;0} MHz | Power {_nvapiService.PowerLimitPercent}% | Voltage {_nvapiService.VoltageOffsetMv:+0;-0;0} mV";
            }
        }

        /// <summary>
        /// Tells the user, independent of any apply-success message, whether the confirmed GPU OC
        /// profile is currently authorized to reapply at OmenCore startup and why. Saving or
        /// selecting a profile never implies startup authorization on its own.
        /// </summary>
        public string GpuOcStartupReapplyChipText
        {
            get
            {
                var config = _configService.Config;
                var confirmedForStartup = config.GpuOc?.ApplyOnStartup == true;
                var model = _systemInfoService?.GetSystemInfo().Model;
                return $"Startup: {StartupRestorePolicy.DescribeTuningStartupReapplyState(config, confirmedForStartup, model, _lastShutdownState)}";
            }
        }

        public System.Windows.Media.Brush GpuOcStartupReapplyChipBrush
        {
            get
            {
                var text = GpuOcStartupReapplyChipText;
                if (text.Contains("Enabled", StringComparison.OrdinalIgnoreCase))
                {
                    return System.Windows.Media.Brushes.LimeGreen;
                }
                if (text.Contains("Blocked", StringComparison.OrdinalIgnoreCase))
                {
                    return System.Windows.Media.Brushes.OrangeRed;
                }
                return System.Windows.Media.Brushes.Gray;
            }
        }

        private bool GpuOcHasMismatch
        {
            get
            {
                if (_nvapiService == null || !GpuNvapiAvailable)
                {
                    return false;
                }

                var powerMismatch = GpuPowerLimitAvailable && _nvapiService.PowerLimitPercent != GpuPowerLimitPercent;
                return _nvapiService.CoreClockOffsetMHz != GpuCoreClockOffset
                    || _nvapiService.MemoryClockOffsetMHz != GpuMemoryClockOffset
                    || powerMismatch
                    || _nvapiService.VoltageOffsetMv != GpuVoltageOffsetMv;
            }
        }

        public string GpuOcStateLabel
        {
            get
            {
                if (!GpuNvapiAvailable)
                {
                    return "Blocked";
                }

                if (GpuOcStatus.Contains("battery", StringComparison.OrdinalIgnoreCase))
                {
                    return "Blocked";
                }

                if (GpuOcStatus.Contains("external", StringComparison.OrdinalIgnoreCase))
                {
                    return "Overwritten";
                }

                if (GpuOcStatus.Contains("partial", StringComparison.OrdinalIgnoreCase) || GpuOcHasMismatch)
                {
                    return "Degraded";
                }

                return "Confirmed";
            }
        }

        public string GpuOcStateIconGlyph => GpuOcStateLabel switch
        {
            "Confirmed" => "✓",
            "Degraded" => "!",
            "Blocked" => "■",
            "Overwritten" => "⟳",
            _ => "•"
        };

        public System.Windows.Media.Brush GpuOcStateIconBrush => GpuOcStateLabel switch
        {
            "Confirmed" => System.Windows.Media.Brushes.LimeGreen,
            "Degraded" => System.Windows.Media.Brushes.Gold,
            "Blocked" => System.Windows.Media.Brushes.OrangeRed,
            "Overwritten" => System.Windows.Media.Brushes.Orange,
            _ => System.Windows.Media.Brushes.Gray
        };

        // GPU OC limits (set by NvapiService based on GPU type)
        public int GpuCoreOffsetMin { get; private set; } = -500;
        public int GpuCoreOffsetMax { get; private set; } = 200;
        public int GpuMemoryOffsetMin { get; private set; } = -500;
        public int GpuMemoryOffsetMax { get; private set; } = 2000;
        public int GpuPowerLimitMin { get; private set; } = 50;
        public int GpuPowerLimitMax { get; private set; } = 115;

        private void NotifyGpuOcMetadataChanged()
        {
            OnPropertyChanged(nameof(GpuOcNotAvailable));
            OnPropertyChanged(nameof(GpuPowerLimitUnavailable));
            OnPropertyChanged(nameof(GpuPowerLimitControlEnabled));
            OnPropertyChanged(nameof(GpuPowerLimitUnavailableText));
            OnPropertyChanged(nameof(GpuExtendedOffsetsAvailable));
            OnPropertyChanged(nameof(GpuOcCapabilityBadgeText));
            OnPropertyChanged(nameof(GpuOcCapabilityDescription));
            OnPropertyChanged(nameof(GpuOcDetectedLimitHeadline));
            OnPropertyChanged(nameof(GpuOcRecommendationText));
            OnPropertyChanged(nameof(GpuCoreOffsetRangeText));
            OnPropertyChanged(nameof(GpuMemoryOffsetRangeText));
            OnPropertyChanged(nameof(GpuPowerLimitRangeText));
            OnPropertyChanged(nameof(GpuOcRequestedChipText));
            OnPropertyChanged(nameof(GpuOcConfirmedChipText));
            OnPropertyChanged(nameof(GpuOcStateLabel));
            OnPropertyChanged(nameof(GpuOcStateIconGlyph));
            OnPropertyChanged(nameof(GpuOcStateIconBrush));
            OnPropertyChanged(nameof(TuningDiagnosticsCompactSummary));
            OnPropertyChanged(nameof(TuningDiagnosticsCompactDetail));
        }

        private static string FormatSignedValue(int value, string unit)
        {
            return value >= 0 ? $"+{value} {unit}" : $"{value} {unit}";
        }

        private bool IsLaptopGpuModel()
        {
            return GpuDisplayName.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
                   GpuDisplayName.Contains("Max-Q", StringComparison.OrdinalIgnoreCase) ||
                   GpuDisplayName.Contains("Mobile", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsRtx50SeriesLaptop()
        {
            return IsLaptopGpuModel() && GpuDisplayName.Contains("RTX 50", StringComparison.OrdinalIgnoreCase);
        }

        private int GetRecommendedGpuCoreOffset()
        {
            var preferred = IsRtx50SeriesLaptop() ? 150 : IsLaptopGpuModel() ? 125 : 175;
            return Math.Clamp(preferred, GpuCoreOffsetMin, GpuCoreOffsetMax);
        }

        private int GetRecommendedGpuMemoryOffset()
        {
            var preferred = IsRtx50SeriesLaptop() ? 400 : IsLaptopGpuModel() ? 300 : 500;
            return Math.Clamp(preferred, GpuMemoryOffsetMin, GpuMemoryOffsetMax);
        }

        private int GetRecommendedGpuPowerLimit()
        {
            if (!GpuPowerLimitAvailable)
            {
                return 100;
            }

            var preferred = IsLaptopGpuModel() ? 105 : 110;
            if (GpuPowerLimitMax < 100)
            {
                preferred = GpuPowerLimitMax;
            }

            return Math.Clamp(preferred, GpuPowerLimitMin, GpuPowerLimitMax);
        }

        private string BuildGpuOcRecommendationText()
        {
            if (!GpuNvapiAvailable)
            {
                return "NVAPI tuning guidance will appear after the GPU is detected.";
            }

            if (!GpuOcAvailable && !GpuPowerLimitAvailable)
            {
                return "NVAPI detected the GPU, but this driver/firmware path does not expose writable tuning controls.";
            }

            if (GpuOcNotAvailable)
            {
                return $"Model-aware guardrail: this {GetGpuOcPlatformLabel()} currently supports power tuning only. Start near {GetRecommendedGpuPowerLimit()}% and treat any clock work as an external-tool workflow.";
            }

            if (GpuPowerLimitUnavailable)
            {
                return GpuOcAvailable
                    ? $"Model-aware guardrail for {GetGpuOcPlatformLabel()}: start around Core {FormatSignedValue(GetRecommendedGpuCoreOffset(), "MHz")} and Memory {FormatSignedValue(GetRecommendedGpuMemoryOffset(), "MHz")}. Leave Power at 100% because NVAPI power policy writes are locked."
                    : "NVAPI tuning writes are locked on this driver/firmware path. Use OEM performance modes for TGP behavior if the machine exposes them.";
            }

            return $"Model-aware guardrail for {GetGpuOcPlatformLabel()}: start around Core {FormatSignedValue(GetRecommendedGpuCoreOffset(), "MHz")}, Memory {FormatSignedValue(GetRecommendedGpuMemoryOffset(), "MHz")}, Power {GetRecommendedGpuPowerLimit()}%. Values close to the detected max should be considered experimental until validated under load.";
        }

        private string GetGpuOcPlatformLabel()
        {
            if (IsRtx50SeriesLaptop())
            {
                return "RTX 50-series laptop GPUs";
            }

            if (IsLaptopGpuModel())
            {
                return "laptop NVIDIA GPUs";
            }

            if (GpuDisplayName.Contains("RTX 40", StringComparison.OrdinalIgnoreCase))
            {
                return "RTX 40-series GPUs";
            }

            if (GpuDisplayName.Contains("RTX 30", StringComparison.OrdinalIgnoreCase))
            {
                return "RTX 30-series GPUs";
            }

            return string.IsNullOrWhiteSpace(GpuDisplayName) ? "this GPU" : GpuDisplayName;
        }

        private string ApplyGpuOcRequestToUi(int requestedCoreOffset, int requestedMemoryOffset, int requestedPowerLimit, int requestedVoltageOffset)
        {
            GpuCoreClockOffset = GpuOcAvailable ? requestedCoreOffset : 0;
            GpuMemoryClockOffset = GpuOcAvailable ? requestedMemoryOffset : 0;
            GpuPowerLimitPercent = GpuPowerLimitAvailable ? requestedPowerLimit : 100;
            GpuVoltageOffsetMv = GpuOcAvailable ? requestedVoltageOffset : 0;

            var adjustments = new List<string>();
            if (requestedCoreOffset != GpuCoreClockOffset)
            {
                adjustments.Add($"core {FormatSignedValue(requestedCoreOffset, "MHz")} -> {FormatSignedValue(GpuCoreClockOffset, "MHz")}");
            }

            if (requestedMemoryOffset != GpuMemoryClockOffset)
            {
                adjustments.Add($"memory {FormatSignedValue(requestedMemoryOffset, "MHz")} -> {FormatSignedValue(GpuMemoryClockOffset, "MHz")}");
            }

            if (requestedPowerLimit != GpuPowerLimitPercent)
            {
                adjustments.Add(GpuPowerLimitAvailable
                    ? $"power {requestedPowerLimit}% -> {GpuPowerLimitPercent}%"
                    : $"power {requestedPowerLimit}% ignored (locked by driver/firmware)");
            }

            if (requestedVoltageOffset != GpuVoltageOffsetMv)
            {
                adjustments.Add($"voltage {FormatSignedValue(requestedVoltageOffset, "mV")} -> {FormatSignedValue(GpuVoltageOffsetMv, "mV")}");
            }

            return adjustments.Count == 0 ? string.Empty : string.Join(", ", adjustments);
        }

        private sealed class GpuOcSnapshot
        {
            public int CoreClockOffsetMHz { get; init; }
            public int MemoryClockOffsetMHz { get; init; }
            public int PowerLimitPercent { get; init; }
            public int VoltageOffsetMv { get; init; }
        }

        private sealed class GpuOcApplyResult
        {
            public required bool CoreSuccess { get; init; }
            public required bool MemorySuccess { get; init; }
            public required bool PowerSuccess { get; init; }
            public required bool VoltageSuccess { get; init; }
            public required string StatusText { get; init; }
            public string? GuardrailNote { get; init; }
            public bool Success => CoreSuccess && MemorySuccess && PowerSuccess && VoltageSuccess;
        }

        private static readonly HashSet<string> BuiltInGpuOcProfileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Stock (Default)",
            "Safe",
            "Balanced",
            "Max Experimental"
        };

        private GpuOcSnapshot CaptureCurrentGpuOcSnapshot()
        {
            return new GpuOcSnapshot
            {
                CoreClockOffsetMHz = _nvapiService?.CoreClockOffsetMHz ?? GpuCoreClockOffset,
                MemoryClockOffsetMHz = _nvapiService?.MemoryClockOffsetMHz ?? GpuMemoryClockOffset,
                PowerLimitPercent = _nvapiService?.PowerLimitPercent ?? GpuPowerLimitPercent,
                VoltageOffsetMv = _nvapiService?.VoltageOffsetMv ?? GpuVoltageOffsetMv
            };
        }

        private bool IsBuiltInGpuOcProfile(string? profileName)
        {
            return !string.IsNullOrWhiteSpace(profileName) && BuiltInGpuOcProfileNames.Contains(profileName);
        }

        private int ClampPresetValue(int preferredValue, int minValue, int maxValue, int step)
        {
            if (maxValue <= 0)
            {
                return 0;
            }

            var clamped = Math.Clamp(preferredValue, Math.Max(0, minValue), maxValue);
            if (step <= 1)
            {
                return clamped;
            }

            return (clamped / step) * step;
        }

        private List<Models.GpuOcProfile> BuildBuiltInGpuOcProfiles()
        {
            var profiles = new List<Models.GpuOcProfile>
            {
                new()
                {
                    Name = "Stock (Default)",
                    CoreClockOffsetMHz = 0,
                    MemoryClockOffsetMHz = 0,
                    PowerLimitPercent = 100,
                    VoltageOffsetMv = 0,
                    Description = "Factory defaults - no overclocking"
                }
            };

            if (!GpuOcAvailable && !GpuPowerLimitAvailable)
            {
                return profiles;
            }

            if (GpuOcNotAvailable)
            {
                profiles.Add(new Models.GpuOcProfile
                {
                    Name = "Safe",
                    CoreClockOffsetMHz = 0,
                    MemoryClockOffsetMHz = 0,
                    PowerLimitPercent = Math.Clamp(95, GpuPowerLimitMin, GpuPowerLimitMax),
                    VoltageOffsetMv = 0,
                    Description = "Power-only profile for cooler, quieter GPU behavior"
                });
                profiles.Add(new Models.GpuOcProfile
                {
                    Name = "Balanced",
                    CoreClockOffsetMHz = 0,
                    MemoryClockOffsetMHz = 0,
                    PowerLimitPercent = Math.Clamp(100, GpuPowerLimitMin, GpuPowerLimitMax),
                    VoltageOffsetMv = 0,
                    Description = "Power-only profile matching the detected stock envelope"
                });
                profiles.Add(new Models.GpuOcProfile
                {
                    Name = "Max Experimental",
                    CoreClockOffsetMHz = 0,
                    MemoryClockOffsetMHz = 0,
                    PowerLimitPercent = GpuPowerLimitMax,
                    VoltageOffsetMv = 0,
                    Description = "Uses the highest detected power limit. Validate stability and temperatures before keeping it."
                });
                return profiles;
            }

            var safeCore = ClampPresetValue(Math.Max(50, GetRecommendedGpuCoreOffset() / 2), GpuCoreOffsetMin, GpuCoreOffsetMax, 25);
            var safeMemory = ClampPresetValue(Math.Max(150, GetRecommendedGpuMemoryOffset() / 2), GpuMemoryOffsetMin, GpuMemoryOffsetMax, 50);
            var safePower = Math.Clamp(100, GpuPowerLimitMin, GpuPowerLimitMax);

            var balancedCore = ClampPresetValue(GetRecommendedGpuCoreOffset(), GpuCoreOffsetMin, GpuCoreOffsetMax, 25);
            var balancedMemory = ClampPresetValue(GetRecommendedGpuMemoryOffset(), GpuMemoryOffsetMin, GpuMemoryOffsetMax, 50);
            var balancedPower = GetRecommendedGpuPowerLimit();

            var maxCore = ClampPresetValue((int)Math.Floor(Math.Max(0, GpuCoreOffsetMax) * 0.9), GpuCoreOffsetMin, GpuCoreOffsetMax, 25);
            var maxMemory = ClampPresetValue((int)Math.Floor(Math.Max(0, GpuMemoryOffsetMax) * 0.85), GpuMemoryOffsetMin, GpuMemoryOffsetMax, 50);
            var maxPower = GpuPowerLimitMax;

            profiles.Add(new Models.GpuOcProfile
            {
                Name = "Safe",
                CoreClockOffsetMHz = safeCore,
                MemoryClockOffsetMHz = safeMemory,
                PowerLimitPercent = safePower,
                VoltageOffsetMv = 0,
                Description = "Conservative starting point tuned to the detected GPU range"
            });
            profiles.Add(new Models.GpuOcProfile
            {
                Name = "Balanced",
                CoreClockOffsetMHz = balancedCore,
                MemoryClockOffsetMHz = balancedMemory,
                PowerLimitPercent = balancedPower,
                VoltageOffsetMv = 0,
                Description = $"Device-aware daily profile for {GetGpuOcPlatformLabel()}"
            });
            profiles.Add(new Models.GpuOcProfile
            {
                Name = "Max Experimental",
                CoreClockOffsetMHz = maxCore,
                MemoryClockOffsetMHz = maxMemory,
                PowerLimitPercent = maxPower,
                VoltageOffsetMv = 0,
                Description = "Near-top detected range. Use Test Apply first and keep only after stability validation."
            });

            return profiles;
        }

        private GpuOcApplyResult ApplyGpuOcValues(int requestedCoreOffset, int requestedMemoryOffset, int requestedPowerLimit, int requestedVoltageOffset, bool persistToConfig, string successPrefix)
        {
            var guardrailNote = ApplyGpuOcRequestToUi(requestedCoreOffset, requestedMemoryOffset, requestedPowerLimit, requestedVoltageOffset);

            bool coreSuccess = true;
            bool memSuccess = true;
            bool powerSuccess = true;
            bool voltageSuccess = true;

            if (_nvapiService == null || !GpuNvapiAvailable)
            {
                return new GpuOcApplyResult
                {
                    CoreSuccess = false,
                    MemorySuccess = false,
                    PowerSuccess = false,
                    VoltageSuccess = false,
                    StatusText = "GPU overclocking not available",
                    GuardrailNote = guardrailNote
                };
            }

            try
            {
                if (GpuOcAvailable && (GpuCoreClockOffset != 0 || _nvapiService.CoreClockOffsetMHz != 0))
                {
                    coreSuccess = _nvapiService.SetCoreClockOffset(GpuCoreClockOffset);
                    _logging.Info($"GPU core clock offset {(coreSuccess ? "applied" : "failed")}: {GpuCoreClockOffset} MHz");
                }

                if (GpuOcAvailable && (GpuMemoryClockOffset != 0 || _nvapiService.MemoryClockOffsetMHz != 0))
                {
                    memSuccess = _nvapiService.SetMemoryClockOffset(GpuMemoryClockOffset);
                    _logging.Info($"GPU memory clock offset {(memSuccess ? "applied" : "failed")}: {GpuMemoryClockOffset} MHz");
                }

                if (GpuPowerLimitAvailable && (GpuPowerLimitPercent != 100 || _nvapiService.PowerLimitPercent != 100))
                {
                    powerSuccess = _nvapiService.SetPowerLimit(GpuPowerLimitPercent);
                    _logging.Info($"GPU power limit {(powerSuccess ? "applied" : "failed")}: {GpuPowerLimitPercent}%");

                    if (!powerSuccess && !_nvapiService.SupportsPowerLimit)
                    {
                        GpuPowerLimitAvailable = false;
                        GpuPowerLimitMin = 100;
                        GpuPowerLimitMax = 100;
                        GpuPowerLimitPercent = 100;
                        OnPropertyChanged(nameof(GpuPowerLimitMin));
                        OnPropertyChanged(nameof(GpuPowerLimitMax));
                        NotifyGpuOcMetadataChanged();

                        var powerLockNote = "power limit ignored (locked by driver/firmware)";
                        guardrailNote = string.IsNullOrEmpty(guardrailNote)
                            ? powerLockNote
                            : $"{guardrailNote}, {powerLockNote}";
                        powerSuccess = true;
                    }
                }
                else if (!GpuPowerLimitAvailable && requestedPowerLimit != 100)
                {
                    _logging.Warn("GPU power limit request ignored because NVAPI power policy writes are locked by driver/firmware");
                }

                if (GpuOcAvailable && (GpuVoltageOffsetMv != 0 || _nvapiService.VoltageOffsetMv != 0))
                {
                    voltageSuccess = _nvapiService.SetVoltageOffset(GpuVoltageOffsetMv);
                    _logging.Info($"GPU voltage offset {(voltageSuccess ? "applied" : "failed")}: {GpuVoltageOffsetMv} mV");
                }

                if (coreSuccess && memSuccess && powerSuccess && voltageSuccess)
                {
                    if (persistToConfig)
                    {
                        SaveGpuOcToConfig(applyOnStartup: false);
                    }

                    var appliedCore = _nvapiService.CoreClockOffsetMHz;
                    var appliedMemory = _nvapiService.MemoryClockOffsetMHz;
                    var appliedPower = _nvapiService.PowerLimitPercent;
                    var appliedVoltage = _nvapiService.VoltageOffsetMv;

                    var statusText = $"{successPrefix}: " +
                        TuningStatusFormatter.BuildGpuOcStatusText(
                            requestedCoreOffset,
                            requestedMemoryOffset,
                            requestedPowerLimit,
                            requestedVoltageOffset,
                            appliedCore,
                            appliedMemory,
                            appliedPower,
                            appliedVoltage,
                            backendAvailable: true,
                            allWritesSucceeded: true);

                    if (!string.IsNullOrEmpty(guardrailNote))
                    {
                        statusText += $" | Guardrails: {guardrailNote}";
                    }

                    return new GpuOcApplyResult
                    {
                        CoreSuccess = true,
                        MemorySuccess = true,
                        PowerSuccess = true,
                        VoltageSuccess = true,
                        StatusText = statusText,
                        GuardrailNote = guardrailNote
                    };
                }

                var failures = new List<string>();
                if (!coreSuccess) failures.Add("core");
                if (!memSuccess) failures.Add("memory");
                if (!powerSuccess) failures.Add("power");
                if (!voltageSuccess) failures.Add("voltage");

                var partialStatus = TuningStatusFormatter.BuildGpuOcStatusText(
                    requestedCoreOffset,
                    requestedMemoryOffset,
                    requestedPowerLimit,
                    requestedVoltageOffset,
                    _nvapiService.CoreClockOffsetMHz,
                    _nvapiService.MemoryClockOffsetMHz,
                    _nvapiService.PowerLimitPercent,
                    _nvapiService.VoltageOffsetMv,
                    backendAvailable: true,
                    allWritesSucceeded: false);

                return new GpuOcApplyResult
                {
                    CoreSuccess = coreSuccess,
                    MemorySuccess = memSuccess,
                    PowerSuccess = powerSuccess,
                    VoltageSuccess = voltageSuccess,
                    StatusText = $"⚠ Partial ({string.Join(", ", failures)} failed): {partialStatus}",
                    GuardrailNote = guardrailNote
                };
            }
            catch (Exception ex)
            {
                _logging.Error($"GPU OC apply failed: {ex.Message}", ex);
                return new GpuOcApplyResult
                {
                    CoreSuccess = false,
                    MemorySuccess = false,
                    PowerSuccess = false,
                    VoltageSuccess = false,
                    StatusText = $"Error: {ex.Message}",
                    GuardrailNote = guardrailNote
                };
            }
        }

        private async Task StartGpuOcTestApplyAsync()
        {
            if (_nvapiService == null || !GpuNvapiAvailable || IsGpuOcTestPending)
            {
                return;
            }

            if (!ValidateGpuOcPowerSourceForIncrease(showDialogIfBlocked: true))
            {
                return;
            }

            // Pre-apply conflict scan
            var conflictReport = await Task.Run(() => TuningConflictGuard.Check(TuningConflictKind.GpuOc));
            SetTuningConflictReport(conflictReport);
            if (conflictReport.HasHighRiskConflict)
            {
                var proceed = System.Windows.MessageBox.Show(
                    $"A conflicting tool is running:\n\n{string.Join("\n", conflictReport.Conflicts.Select(c => $"• {c.Title}: {c.Suggestion}"))}\n\nApplying GPU overclocking while this tool is active may cause instability or a driver crash.\n\nDo you want to continue anyway?",
                    "Tuning Conflict Detected",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                if (proceed != System.Windows.MessageBoxResult.Yes)
                    return;
            }

            var confirmation = System.Windows.MessageBox.Show(
                "Test Apply will apply the current GPU tuning for 30 seconds and then automatically restore the previous GPU state unless you press Keep. Continue?",
                "Test GPU Tuning",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (confirmation != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            SetGpuOcTestPendingFlag(true);
            _gpuOcTestSnapshot = CaptureCurrentGpuOcSnapshot();
            var testResult = ApplyGpuOcValues(GpuCoreClockOffset, GpuMemoryClockOffset, GpuPowerLimitPercent, GpuVoltageOffsetMv, false, "✓ Test applied");
            GpuOcStatus = testResult.StatusText;

            if (!testResult.Success)
            {
                SetGpuOcTestPendingFlag(false);
                _gpuOcTestSnapshot = null;
                GpuOcTestStatusText = "Test Apply did not start because one or more GPU settings failed to apply.";
                return;
            }

            _gpuOcTestCancellation?.Cancel();
            _gpuOcTestCancellation?.Dispose();
            _gpuOcTestCancellation = new CancellationTokenSource();

            IsGpuOcTestPending = true;
            GpuOcTestCountdownSeconds = 30;
            GpuOcTestStatusText = "Test tuning is live. Run a quick benchmark or game, then press Keep if stable.";
            _logging.Info("GPU OC test apply started for 30 seconds");

            try
            {
                while (GpuOcTestCountdownSeconds > 0)
                {
                    await Task.Delay(1000, _gpuOcTestCancellation.Token);
                    GpuOcTestCountdownSeconds--;
                }

                RevertGpuOcTest("GPU test expired; previous tuning restored.");
            }
            catch (OperationCanceledException)
            {
                _logging.Info("GPU OC test apply countdown cancelled");
            }
        }

        private void ConfirmGpuOcTest()
        {
            if (!IsGpuOcTestPending)
            {
                return;
            }

            _gpuOcTestCancellation?.Cancel();
            _gpuOcTestCancellation?.Dispose();
            _gpuOcTestCancellation = null;
            _gpuOcTestSnapshot = null;
            IsGpuOcTestPending = false;
            GpuOcTestCountdownSeconds = 0;
            SetGpuOcTestPendingFlag(false);
            RecordConfirmedGpuOcMetadata();
            SaveGpuOcToConfig(applyOnStartup: true);
            GpuOcStatus = GpuOcAvailable
                ? $"✓ Test confirmed: Core {GpuCoreClockOffsetText}, Mem {GpuMemoryClockOffsetText}, Power {GpuPowerLimitText}, Voltage {GpuVoltageOffsetText}"
                : GpuPowerLimitAvailable
                    ? $"✓ Test confirmed: Power {GpuPowerLimitText}"
                    : "✓ Test confirmed: supported GPU tuning kept";
            GpuOcTestStatusText = "Test tuning was kept and saved for startup reapply.";
            _logging.Info("GPU OC test apply confirmed by user");
        }

        /// <summary>
        /// Called on app exit. A GPU overclock or CPU undervolt still in its 30-second Test Apply
        /// window has not been kept, so it must not outlive the app: NVAPI offsets and undervolt
        /// writes stay live until reboot or driver reset. Reverts both synchronously (the normal
        /// undervolt revert is fire-and-forget, which would race the service's disposal).
        /// </summary>
        public void RevertPendingTuningTestsForShutdown()
        {
            if (IsGpuOcTestPending)
            {
                _gpuOcTestCancellation?.Cancel();
                try { RevertGpuOcTest("OmenCore closed during the GPU test; previous tuning restored."); }
                catch (Exception ex) { _logging.Warn($"GPU OC test revert on exit failed: {ex.Message}"); }
            }

            if (IsCpuUndervoltTestPending && _cpuUndervoltTestSnapshot is { } snapshot)
            {
                _cpuUndervoltTestCancellation?.Cancel();
                _cpuUndervoltTestCancellation?.Dispose();
                _cpuUndervoltTestCancellation = null;
                _cpuUndervoltTestSnapshot = null;
                IsCpuUndervoltTestPending = false;
                SetUndervoltTestPendingFlag(false);
                try
                {
                    var revert = new UndervoltOffset { CoreMv = snapshot.CoreMv, CacheMv = snapshot.CacheMv };
                    if (_undervoltService.ApplyAsync(revert).Wait(TimeSpan.FromSeconds(3)))
                        _logging.Info($"CPU undervolt test reverted on exit: Core={snapshot.CoreMv} mV, Cache={snapshot.CacheMv} mV");
                    else
                        _logging.Warn("CPU undervolt test revert on exit timed out");
                }
                catch (Exception ex)
                {
                    _logging.Warn($"CPU undervolt test revert on exit failed: {ex.Message}");
                }
            }
        }

        private void RevertGpuOcTest(string statusText)
        {
            var snapshot = _gpuOcTestSnapshot;

            _gpuOcTestCancellation?.Dispose();
            _gpuOcTestCancellation = null;
            _gpuOcTestSnapshot = null;
            IsGpuOcTestPending = false;
            GpuOcTestCountdownSeconds = 0;
            SetGpuOcTestPendingFlag(false);

            if (snapshot == null)
            {
                GpuOcTestStatusText = "No test snapshot was available to restore.";
                return;
            }

            var revertResult = ApplyGpuOcValues(
                snapshot.CoreClockOffsetMHz,
                snapshot.MemoryClockOffsetMHz,
                snapshot.PowerLimitPercent,
                snapshot.VoltageOffsetMv,
                false,
                "✓ Reverted");

            GpuOcStatus = revertResult.StatusText;
            GpuOcTestStatusText = statusText;
            _logging.Info(statusText);
        }
        
        private async Task StartCpuUndervoltTestApplyAsync()
        {
            if (!IsUndervoltSupported || IsCpuUndervoltTestPending)
            {
                return;
            }

            _undervoltApplyAttempted = true;

            // Pre-apply conflict scan
            var conflictReport = await Task.Run(() => TuningConflictGuard.Check(TuningConflictKind.CpuUndervolt));
            SetTuningConflictReport(conflictReport);
            if (conflictReport.HasHighRiskConflict)
            {
                var proceed = System.Windows.MessageBox.Show(
                    $"A conflicting tool is running:\n\n{string.Join("\n", conflictReport.Conflicts.Select(c => $"• {c.Title}: {c.Suggestion}"))}\n\nApplying a CPU undervolt while this tool is active may cause instability or a crash.\n\nDo you want to continue anyway?",
                    "Tuning Conflict Detected",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                if (proceed != System.Windows.MessageBoxResult.Yes)
                    return;
            }

            var confirmation = System.Windows.MessageBox.Show(
                "Test Apply will apply the current CPU undervolt for 30 seconds and then automatically restore the previous CPU voltage unless you press Keep. Continue?",
                "Test CPU Undervolt",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (confirmation != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            SetUndervoltTestPendingFlag(true);
            // Snapshot current offset before applying
            _cpuUndervoltTestSnapshot = (RequestedCoreOffset, RequestedCacheOffset);

            // Apply requested values (hardware-only, no config save)
            try
            {
                UndervoltLastActionText = "Applying test CPU undervolt...";
                UndervoltLastActionColor = System.Windows.Media.Brushes.SkyBlue;

                var testOffset = new UndervoltOffset
                {
                    CoreMv = RequestedCoreOffset,
                    CacheMv = RequestedCacheOffset
                };
                if (EnablePerCoreUndervolt && RequestedPerCoreOffsets != null)
                {
                    testOffset.PerCoreOffsetsMv = RequestedPerCoreOffsets;
                }
                await _undervoltService.ApplyAsync(testOffset);
            }
            catch (Exception ex)
            {
                _logging.Error("CPU undervolt test apply failed", ex);
                SetUndervoltTestPendingFlag(false);
                _cpuUndervoltTestSnapshot = null;
                CpuUndervoltTestStatusText = $"Test Apply did not start: {ex.Message}";
                UndervoltLastActionText = $"Test failed: {ex.Message}";
                UndervoltLastActionColor = System.Windows.Media.Brushes.OrangeRed;
                return;
            }

            _cpuUndervoltTestCancellation?.Cancel();
            _cpuUndervoltTestCancellation?.Dispose();
            _cpuUndervoltTestCancellation = new CancellationTokenSource();

            IsCpuUndervoltTestPending = true;
            CpuUndervoltTestCountdownSeconds = 30;
            CpuUndervoltTestStatusText = "Test undervolt is live. Run a stress test or game, then press Keep if stable.";
            UndervoltLastActionText = IsAmdCpu
                ? $"Test CO applied: Core {RequestedCoreOffset:+0;-0;0} mV eq."
                : $"Test undervolt applied: Core {RequestedCoreOffset:+0;-0;0} mV, Cache {RequestedCacheOffset:+0;-0;0} mV";
            UndervoltLastActionColor = System.Windows.Media.Brushes.SkyBlue;
            _logging.Info($"CPU undervolt test apply started: Core={RequestedCoreOffset} mV, Cache={RequestedCacheOffset} mV");

            try
            {
                var token = _cpuUndervoltTestCancellation.Token;
                while (CpuUndervoltTestCountdownSeconds > 0)
                {
                    await Task.Delay(1000, token);
                    CpuUndervoltTestCountdownSeconds--;
                }

                RevertCpuUndervoltTest("CPU undervolt test expired; previous voltage restored.");
            }
            catch (OperationCanceledException)
            {
                _logging.Info("CPU undervolt test countdown cancelled");
            }
        }

        private void ConfirmCpuUndervoltTest()
        {
            if (!IsCpuUndervoltTestPending)
            {
                return;
            }

            _cpuUndervoltTestCancellation?.Cancel();
            _cpuUndervoltTestCancellation?.Dispose();
            _cpuUndervoltTestCancellation = null;
            _cpuUndervoltTestSnapshot = null;
            IsCpuUndervoltTestPending = false;
            CpuUndervoltTestCountdownSeconds = 0;
            SetUndervoltTestPendingFlag(false);

            // Persist current values and enable startup reapply now that the user confirmed stability.
            var config = _configService.Config;
            config.Undervolt ??= new UndervoltPreferences();
            config.Undervolt.DefaultOffset ??= new UndervoltOffset();
            config.Undervolt.DefaultOffset.CoreMv = RequestedCoreOffset;
            config.Undervolt.DefaultOffset.CacheMv = RequestedCacheOffset;
            config.Undervolt.EnablePerCoreUndervolt = EnablePerCoreUndervolt;
            config.Undervolt.PerCoreOffsetsMv = RequestedPerCoreOffsets?.Clone() as int?[];
            config.Undervolt.RespectExternalControllers = RespectExternalUndervolt;
            config.Undervolt.ApplyOnStartup = true;
            config.Undervolt.LastConfirmedOffset = new UndervoltOffset
            {
                CoreMv = RequestedCoreOffset,
                CacheMv = RequestedCacheOffset,
                PerCoreOffsetsMv = RequestedPerCoreOffsets?.Clone() as int?[]
            };
            config.Undervolt.LastConfirmedAtUtc = DateTime.UtcNow;
            config.Undervolt.PendingTestApply = false;
            config.Undervolt.StartupPendingConfirmation = false;
            config.Undervolt.LastStartupHadUnconfirmedState = false;
            _configService.Save(config);

            CpuUndervoltTestStatusText = "Test undervolt was kept and saved for startup reapply.";
            UndervoltLastActionText = IsAmdCpu
                ? $"✓ Test confirmed: Core {RequestedCoreOffset:+0;-0;0} mV eq. (startup reapply enabled)"
                : $"✓ Test confirmed: Core {RequestedCoreOffset:+0;-0;0} mV, Cache {RequestedCacheOffset:+0;-0;0} mV (startup reapply enabled)";
            UndervoltLastActionColor = System.Windows.Media.Brushes.Lime;
            _logging.Info($"CPU undervolt test confirmed, startup reapply enabled: Core={RequestedCoreOffset} mV, Cache={RequestedCacheOffset} mV");
        }

        private void RevertCpuUndervoltTest(string statusText)
        {
            var snapshot = _cpuUndervoltTestSnapshot;

            _cpuUndervoltTestCancellation?.Dispose();
            _cpuUndervoltTestCancellation = null;
            _cpuUndervoltTestSnapshot = null;
            IsCpuUndervoltTestPending = false;
            CpuUndervoltTestCountdownSeconds = 0;
            SetUndervoltTestPendingFlag(false);

            if (snapshot == null)
            {
                CpuUndervoltTestStatusText = "No test snapshot was available to restore.";
                return;
            }

            RequestedCoreOffset = snapshot.Value.CoreMv;
            RequestedCacheOffset = snapshot.Value.CacheMv;

            _ = Task.Run(async () =>
            {
                try
                {
                    var revertOffset = new UndervoltOffset
                    {
                        CoreMv = snapshot.Value.CoreMv,
                        CacheMv = snapshot.Value.CacheMv
                    };
                    await _undervoltService.ApplyAsync(revertOffset);
                    _logging.Info($"CPU undervolt test reverted: Core={snapshot.Value.CoreMv} mV, Cache={snapshot.Value.CacheMv} mV");
                }
                catch (Exception ex)
                {
                    _logging.Error("CPU undervolt test revert failed", ex);
                }
            });

            UndervoltLastActionText = IsAmdCpu
                ? $"Test reverted: Core {snapshot.Value.CoreMv:+0;-0;0} mV eq. restored"
                : $"Test reverted: Core {snapshot.Value.CoreMv:+0;-0;0} mV, Cache {snapshot.Value.CacheMv:+0;-0;0} mV restored";
            UndervoltLastActionColor = System.Windows.Media.Brushes.Orange;
            CpuUndervoltTestStatusText = statusText;
            _logging.Info(statusText);
        }

        // GPU OC Profiles
        public ObservableCollection<Models.GpuOcProfile> GpuOcProfiles { get; } = new();
        
        private Models.GpuOcProfile? _selectedGpuOcProfile;
        public Models.GpuOcProfile? SelectedGpuOcProfile
        {
            get => _selectedGpuOcProfile;
            set
            {
                if (_selectedGpuOcProfile != value)
                {
                    _selectedGpuOcProfile = value;
                    OnPropertyChanged();
                    if (value != null)
                    {
                        LoadGpuOcProfile(value);
                    }
                }
            }
        }
        
        private string _newGpuOcProfileName = "";
        public string NewGpuOcProfileName
        {
            get => _newGpuOcProfileName;
            set
            {
                if (_newGpuOcProfileName != value)
                {
                    _newGpuOcProfileName = value;
                    OnPropertyChanged();
                }
            }
        }

        // CPU Power Limits (PL1/PL2)
        // Baseline values captured from hardware on first successful InitializeCpuPowerLimits
        // call; used by ResetCpuPowerLimits so it restores actual BIOS defaults, not guesses.
        private int _initialPl1Watts;
        private int _initialPl2Watts;

        private int _cpuPl1Watts = 45;
        public int CpuPl1Watts
        {
            get => _cpuPl1Watts;
            set
            {
                if (_cpuPl1Watts != value)
                {
                    _cpuPl1Watts = Math.Clamp(value, CpuPl1Min, CpuPl1Max);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CpuPl1Text));
                }
            }
        }

        public string CpuPl1Text => $"{CpuPl1Watts}W";

        private int _cpuPl2Watts = 65;
        public int CpuPl2Watts
        {
            get => _cpuPl2Watts;
            set
            {
                if (_cpuPl2Watts != value)
                {
                    _cpuPl2Watts = Math.Clamp(value, CpuPl2Min, CpuPl2Max);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CpuPl2Text));
                }
            }
        }

        public string CpuPl2Text => $"{CpuPl2Watts}W";

        private bool _cpuPowerLimitsAvailable;
        public bool CpuPowerLimitsAvailable
        {
            get => _cpuPowerLimitsAvailable;
            private set
            {
                if (_cpuPowerLimitsAvailable != value)
                {
                    _cpuPowerLimitsAvailable = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _cpuPowerLimitsStatus = "Detecting...";
        public string CpuPowerLimitsStatus
        {
            get => _cpuPowerLimitsStatus;
            private set
            {
                if (_cpuPowerLimitsStatus != value)
                {
                    _cpuPowerLimitsStatus = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _cpuPowerLimitsLocked;
        public bool CpuPowerLimitsLocked
        {
            get => _cpuPowerLimitsLocked;
            private set
            {
                if (_cpuPowerLimitsLocked != value)
                {
                    _cpuPowerLimitsLocked = value;
                    OnPropertyChanged();
                }
            }
        }

        private double _currentPl1Watts;
        public double CurrentPl1Watts
        {
            get => _currentPl1Watts;
            private set
            {
                if (Math.Abs(_currentPl1Watts - value) > 0.1)
                {
                    _currentPl1Watts = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CurrentPl1Text));
                }
            }
        }

        public string CurrentPl1Text => $"Current: {CurrentPl1Watts:F0}W";

        private double _currentPl2Watts;
        public double CurrentPl2Watts
        {
            get => _currentPl2Watts;
            private set
            {
                if (Math.Abs(_currentPl2Watts - value) > 0.1)
                {
                    _currentPl2Watts = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CurrentPl2Text));
                }
            }
        }

        public string CurrentPl2Text => $"Current: {CurrentPl2Watts:F0}W";

        public string CpuPl1Description => "Sustained power limit (PL1) - Long-term sustained TDP";
        public string CpuPl2Description => "Burst power limit (PL2) - Short-term turbo boost power";

        // CPU PL limits (vary by CPU model)
        public int CpuPl1Min { get; private set; } = 15;
        public int CpuPl1Max { get; private set; } = 65;
        public int CpuPl2Min { get; private set; } = 25;
        public int CpuPl2Max { get; private set; } = 115;
        
        // TCC Offset (CPU Temperature Limit)
        private TccOffsetStatus _tccStatus = TccOffsetStatus.CreateUnsupported();
        public TccOffsetStatus TccStatus
        {
            get => _tccStatus;
            private set
            {
                _tccStatus = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TccStatusText));
                OnPropertyChanged(nameof(TccEffectiveLimit));
                OnPropertyChanged(nameof(TccSliderMaximum));
            }
        }
        
        private int _requestedTccOffset;
        public int RequestedTccOffset
        {
            get => _requestedTccOffset;
            set
            {
                if (_requestedTccOffset != value)
                {
                    _requestedTccOffset = Math.Clamp(value, 0, 63);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RequestedTempLimit));
                }
            }
        }
        
        public int RequestedTempLimit => TccStatus.TjMax - RequestedTccOffset;
        public string TccStatusText => TccStatus.StatusMessage;
        public int TccEffectiveLimit => TccStatus.EffectiveLimit;
        public int TccSliderMaximum => TccStatus.TjMax > 0 ? TccStatus.TjMax - 50 : 50; // Don't allow limiting below 50°C
        
        public ICommand ApplyTccOffsetCommand { get; private set; } = null!;
        public ICommand ResetTccOffsetCommand { get; private set; } = null!;
        
        public ICommand ApplyUndervoltPresetCommand { get; }
        public ICommand ApplyAggressiveUndervoltCommand { get; }
        public ICommand ApplyGpuPowerBoostCommand { get; }

        public ICommand ApplyPerformanceModeCommand { get; }
        public ICommand ApplyUndervoltCommand { get; }
        public ICommand ResetUndervoltCommand { get; }
        public ICommand TestUndervoltCommand { get; }
        public ICommand ConfirmUndervoltTestCommand { get; }
        public ICommand ApplyGpuOcCommand { get; }
        public ICommand ResetGpuOcCommand { get; }
        public ICommand TestGpuOcCommand { get; }
        public ICommand ConfirmGpuOcTestCommand { get; }
        public ICommand SaveGpuOcProfileCommand { get; }
        public ICommand DeleteGpuOcProfileCommand { get; }
        public ICommand ApplyAmdPowerLimitsCommand { get; }
        public ICommand ResetAmdPowerLimitsCommand { get; }
        public ICommand RefreshAmdPowerLimitReadbackCommand { get; }
        public ICommand ApplyCpuPowerLimitsCommand { get; }
        public ICommand ResetCpuPowerLimitsCommand { get; }
        public ICommand RefreshCpuPowerLimitsCommand { get; }
        public ICommand ApplySafeTuningRollbackCommand { get; }
        public ICommand DismissFanPerformanceInfoBannerCommand { get; }

        public SystemControlViewModel(
            UndervoltService undervoltService, 
            PerformanceModeService performanceModeService, 
            OmenGamingHubCleanupService cleanupService,
            SystemRestoreService restoreService,
            GpuSwitchService gpuSwitchService,
            LoggingService logging,
            ConfigurationService configService,
            HpWmiBios? wmiBios = null,
            OghServiceProxy? oghProxy = null,
            SystemInfoService? systemInfoService = null,
            NvapiService? nvapiService = null,
            FanService? fanService = null,
            HardwareMonitoringService? hardwareMonitoringService = null,
            IEcAccess? ecAccess = null,
            AmdGpuService? amdGpuService = null,
            RuntimeEcOperationCoordinator? ecOperationCoordinator = null,
            DeviceCapabilities? capabilities = null)
        {
            _undervoltService = undervoltService;
            _performanceModeService = performanceModeService;
            _logging = logging;
            _configService = configService;
            _wmiBios = wmiBios;
            Maintenance = new SystemMaintenanceViewModel(gpuSwitchService, cleanupService, restoreService, logging, wmiBios);
            NvidiaPower = new NvidiaPowerViewModel(configService, new NvidiaPowerService(fanService, logging), logging);
            _oghProxy = oghProxy;
            _systemInfoService = systemInfoService;
            _nvapiService = nvapiService;
            _fanService = fanService;
            _hardwareMonitoringService = hardwareMonitoringService;
            _ecAccess = ecAccess;
            _amdGpuService = amdGpuService;
            _ecOperationCoordinator = ecOperationCoordinator ?? new RuntimeEcOperationCoordinator(logging);
            Capabilities = capabilities;

            // Safety-first: detect interrupted/unconfirmed tuning tests from previous session
            // and force a safe reset before any startup reapply operations run.
            RecoverUnconfirmedTuningProfilesAtStartup();

            if (_hardwareMonitoringService != null)
            {
                _hardwareMonitoringService.SampleUpdated += OnMonitoringSampleUpdated;
            }

            // Initialize GPU OC if available
            InitializeGpuOc();

            _undervoltService.StatusChanged += (s, status) => 
            {
                UndervoltStatus = status;
                OnPropertyChanged(nameof(UndervoltStatusText));
                OnPropertyChanged(nameof(UndervoltStatusColor));
                OnPropertyChanged(nameof(IsUndervoltSupported));
                OnPropertyChanged(nameof(UndervoltNotSupportedReason));
                OnPropertyChanged(nameof(UndervoltSectionTitle));
                OnPropertyChanged(nameof(UndervoltActionLabel));
                OnPropertyChanged(nameof(UndervoltGuidanceText));
                OnPropertyChanged(nameof(UndervoltBackendText));
                OnPropertyChanged(nameof(HasExternalUndervoltController));
                OnPropertyChanged(nameof(ExternalControllerName));
                OnPropertyChanged(nameof(ExternalControllerWarning));
                OnPropertyChanged(nameof(ExternalControllerHowToFix));
                (ApplyUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (ResetUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (TestUndervoltCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            };

            ApplyPerformanceModeCommand = new RelayCommand(_ => ApplyPerformanceMode(), _ => SelectedPerformanceMode != null);
            SelectPerformanceModeCommand = new RelayCommand(param => SelectPerformanceMode(param?.ToString() ?? "Balanced"));
            ApplyUndervoltCommand = new AsyncRelayCommand(_ => ApplyUndervoltAsync(), _ => IsUndervoltSupported && !IsCpuUndervoltTestPending && (!RespectExternalUndervolt || !UndervoltStatus.HasExternalController));
            ResetUndervoltCommand = new AsyncRelayCommand(_ => ResetUndervoltAsync(), _ => IsUndervoltSupported && !IsCpuUndervoltTestPending);
            TestUndervoltCommand = new AsyncRelayCommand(_ => StartCpuUndervoltTestApplyAsync(), _ => IsUndervoltSupported && !IsCpuUndervoltTestPending);
            ConfirmUndervoltTestCommand = new RelayCommand(_ => ConfirmCpuUndervoltTest(), _ => IsCpuUndervoltTestPending);
            ApplyUndervoltPresetCommand = new AsyncRelayCommand(ApplyUndervoltPresetAsync);
            ApplyAggressiveUndervoltCommand = new AsyncRelayCommand(_ => ApplyAggressiveUndervoltAsync());
            ApplyGpuPowerBoostCommand = new RelayCommand(_ => ApplyGpuPowerBoost(), _ => GpuPowerBoostAvailable);
            ApplyPowerGainCommand = new RelayCommand(_ => ApplyPowerGain(), _ => PowerGainAvailable);
            ApplyGpuOcCommand = new RelayCommand(_ => ApplyGpuOc(), _ => GpuNvapiAvailable && (GpuOcAvailable || GpuPowerLimitAvailable) && !IsGpuOcTestPending);
            ResetGpuOcCommand = new RelayCommand(_ => ResetGpuOc(), _ => GpuNvapiAvailable && (GpuOcAvailable || GpuPowerLimitAvailable) && !IsGpuOcTestPending);
            TestGpuOcCommand = new AsyncRelayCommand(_ => StartGpuOcTestApplyAsync(), _ => GpuNvapiAvailable && (GpuOcAvailable || GpuPowerLimitAvailable) && !IsGpuOcTestPending);
            ConfirmGpuOcTestCommand = new RelayCommand(_ => ConfirmGpuOcTest(), _ => IsGpuOcTestPending);
            
            // AMD GPU OC commands
            ApplyAmdGpuOcCommand = new RelayCommand(_ => ApplyAmdGpuOc(), _ => _amdGpuService?.IsAvailable == true);
            ResetAmdGpuCommand = new RelayCommand(_ => ResetAmdGpuOc(), _ => _amdGpuService?.IsAvailable == true);
            // Allow profile save for power-limit-only models (GpuPowerLimitAvailable) as well
            // as full OC models (GpuOcAvailable) — both paths can persist named profiles
            SaveGpuOcProfileCommand = new RelayCommand(_ => SaveGpuOcProfile(), _ => (GpuOcAvailable || GpuPowerLimitAvailable) && !string.IsNullOrWhiteSpace(NewGpuOcProfileName));
            DeleteGpuOcProfileCommand = new RelayCommand(_ => DeleteGpuOcProfile(), _ => SelectedGpuOcProfile != null);
            ApplyTccOffsetCommand = new RelayCommand(_ => ApplyTccOffset(), _ => TccStatus.IsSupported);
            ResetTccOffsetCommand = new RelayCommand(_ => ResetTccOffset(), _ => TccStatus.IsSupported);
            ApplyAmdPowerLimitsCommand = new RelayCommand(_ => ApplyAmdPowerLimits(), _ => AmdPowerLimitsAvailable);
            ResetAmdPowerLimitsCommand = new RelayCommand(_ => ResetAmdPowerLimits(), _ => AmdPowerLimitsAvailable);
            RefreshAmdPowerLimitReadbackCommand =
                new RelayCommand(_ => RefreshAmdPowerLimitReadback(), _ => AmdPowerLimitsAvailable);
            ApplyCpuPowerLimitsCommand = new RelayCommand(_ => ApplyCpuPowerLimits(), _ => CpuPowerLimitsAvailable && !CpuPowerLimitsLocked);
            ResetCpuPowerLimitsCommand = new RelayCommand(_ => ResetCpuPowerLimits(), _ => CpuPowerLimitsAvailable && !CpuPowerLimitsLocked);
            RefreshCpuPowerLimitsCommand = new RelayCommand(_ => RefreshCpuPowerLimits());
            ApplySafeTuningRollbackCommand = new AsyncRelayCommand(_ => ApplySafeTuningRollbackAsync());
            DismissFanPerformanceInfoBannerCommand = new RelayCommand(_ => DismissFanPerformanceInfoBanner());
            RememberCurrentStateToModeCommand = new RelayCommand(_ => RememberCurrentStateToMode());
            
            // Detect AMD CPU
            var cpuVendorEnum = Hardware.CpuUndervoltProviderFactory.DetectedVendor;
            IsAmdCpu = cpuVendorEnum == Hardware.CpuUndervoltProviderFactory.CpuVendor.AMD;
            CpuVendor = cpuVendorEnum == Hardware.CpuUndervoltProviderFactory.CpuVendor.AMD ? "AMD" : "Intel";
            CpuDisplayName = Hardware.CpuUndervoltProviderFactory.CpuName;
            OnPropertyChanged(nameof(UndervoltSectionTitle));
            OnPropertyChanged(nameof(UndervoltActionLabel));
            OnPropertyChanged(nameof(UndervoltGuidanceText));
            OnPropertyChanged(nameof(UndervoltBackendText));
            
            // Restore AMD power limits if applicable
            if (IsAmdCpu)
            {
                RestoreAmdPowerLimitsFromConfig();
            }
            
            // Load saved GPU OC profiles
            LoadGpuOcProfiles();

            foreach (var mode in BuildPerformanceModesForUi(_configService.Config))
            {
                PerformanceModes.Add(mode);
            }
            
            // Restore last selected performance mode from config, or default to Balanced
            var savedModeName = _configService.Config.LastPerformanceModeName;
            var savedMode = !string.IsNullOrWhiteSpace(savedModeName)
                ? PerformanceModes.FirstOrDefault(m => m.Name.Equals(savedModeName, StringComparison.OrdinalIgnoreCase))
                : null;
            savedMode ??= PerformanceModes.FirstOrDefault(m => m.Name.Equals("Balanced", StringComparison.OrdinalIgnoreCase));

            // Assign directly to the backing field instead of going through the public setter.
            // The setter calls SavePerformanceModeToConfig on every assignment, which would
            // silently overwrite the user's saved choice with "Balanced" whenever the saved
            // mode name can't be resolved (e.g. name mismatch after a locale change or if the
            // mode was removed). Config persistence should only happen on explicit user action
            // (ApplyPerformanceModeCommand / SelectPerformanceModeCommand).
            _selectedPerformanceMode = savedMode ?? PerformanceModes.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedPerformanceMode));
            OnPropertyChanged(nameof(CurrentPerformanceModeName));
            OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
            OnPropertyChanged(nameof(PerformanceModeVisualState));
            OnPropertyChanged(nameof(PerformanceModeVisualLabel));
            OnPropertyChanged(nameof(IsQuietMode));
            OnPropertyChanged(nameof(IsBalancedMode));
            OnPropertyChanged(nameof(IsPerformanceMode));

            bool startupPerformanceRestoreEnabled = ShouldRunStartupHardwareRestore(StartupRestoreCategory.Performance);
            bool startupTuningRestoreEnabled = ShouldRunStartupHardwareRestore(StartupRestoreCategory.Tuning);
            
            if (savedMode != null)
            {
                _logging.Info($"Restored last performance mode: {savedModeName}");

                if (startupPerformanceRestoreEnabled)
                {
                    // Actually apply the saved performance mode on startup
                    // Schedule with delay to ensure BIOS is ready
                    RunStartupTask(
                        () => ReapplySettingWithRetryAsync(
                            "Performance Mode",
                            () => ReapplySavedPerformanceMode(savedMode),
                            maxRetries: 3,
                            initialDelayMs: 2000,
                            maxDelayMs: 5000
                        ),
                        "Performance Mode restore");
                }
                else
                {
                    _logging.Warn("Startup performance restore is disabled - skipping automatic Performance Mode reapply");
                    MarkSavedModeNotAppliedAtStartup();
                }
            }
            
            // Restore last GPU Power Boost level from config
            var savedGpuBoostLevel = _configService.Config.LastGpuPowerBoostLevel;
            if (!string.IsNullOrEmpty(savedGpuBoostLevel) && GpuPowerBoostLevels.Contains(savedGpuBoostLevel))
            {
                _gpuPowerBoostLevel = savedGpuBoostLevel;
                _logging.Info($"Restored last GPU Power Boost level from config: {savedGpuBoostLevel}");

                if (startupPerformanceRestoreEnabled)
                {
                    // Reapply the saved GPU Power Boost level on startup with proper retry logic
                    // This fixes the issue where GPU TGP resets to Minimum after reboot
                    RunStartupTask(
                        () => ReapplySettingWithRetryAsync(
                            "GPU Power Boost",
                            () => ReapplySavedGpuPowerBoost(savedGpuBoostLevel),
                            maxRetries: 5,
                            initialDelayMs: 1500,
                            maxDelayMs: 5000
                        ),
                        "GPU Power Boost restore");
                }
                else
                {
                    _logging.Warn("Startup performance restore is disabled - skipping automatic GPU Power Boost reapply");
                }
            }

            // Power gain: there is no readback, so the saved value is re-sent at startup when it is above 0.
            _powerGainWatts = Math.Clamp(_configService.Config.PowerGainWatts, 0, HpWmiBios.MaxPowerGainWatts);
            if (_powerGainWatts > 0 && PowerGainAvailable && startupPerformanceRestoreEnabled)
            {
                var savedGain = _powerGainWatts;
                RunStartupTask(
                    () => ReapplySettingWithRetryAsync(
                        "Power gain",
                        () => { if (_wmiBios?.SetPowerGain(savedGain) != true) throw new InvalidOperationException("Power gain write refused"); },
                        maxRetries: 3,
                        initialDelayMs: 1500,
                        maxDelayMs: 5000),
                    "Power gain restore");
            }

            // Detect GPU Power Boost availability
            DetectGpuPowerBoost();
            RefreshGpuPowerPolicy();

            // Initialize TCC offset (Intel CPU temperature limit)
            InitializeTccOffset();

            // Initialize CPU power limits (PL1/PL2)
            InitializeCpuPowerLimits();
            
            // Load undervolt preferences from config (with null safety)
            var undervoltPrefs = _configService.Config.Undervolt ?? new UndervoltPreferences();
            var defaultOffset = undervoltPrefs.DefaultOffset ?? new UndervoltOffset();
            RequestedCoreOffset = defaultOffset.CoreMv;
            RequestedCacheOffset = defaultOffset.CacheMv;
            EnablePerCoreUndervolt = undervoltPrefs.EnablePerCoreUndervolt;
            RequestedPerCoreOffsets = undervoltPrefs.PerCoreOffsetsMv?.Clone() as int?[];
            RespectExternalUndervolt = undervoltPrefs.RespectExternalControllers;

            // Startup reapply for CPU undervolt — only when ApplyOnStartup was set by Test Apply -> Keep.
            if (undervoltPrefs.ApplyOnStartup && startupTuningRestoreEnabled && (defaultOffset.CoreMv != 0 || defaultOffset.CacheMv != 0))
            {
                var coreToRestore = defaultOffset.CoreMv;
                var cacheToRestore = defaultOffset.CacheMv;
                _logging.Info($"Scheduling startup CPU undervolt reapply: Core={coreToRestore} mV, Cache={cacheToRestore} mV");
                RunStartupTask(
                    () => ReapplySettingWithRetryAsync(
                        "CPU Undervolt",
                        async () =>
                        {
                            var offset = new UndervoltOffset { CoreMv = coreToRestore, CacheMv = cacheToRestore };
                            await _undervoltService.ApplyAsync(offset);
                            _logging.Info($"Startup CPU undervolt reapplied: Core={coreToRestore} mV, Cache={cacheToRestore} mV");
                        },
                        maxRetries: 3,
                        initialDelayMs: 3000,
                        maxDelayMs: 8000
                    ),
                    "CPU Undervolt startup restore");
            }

            
            // Initialize per-core offset view models
            InitializePerCoreOffsets();

            // Last: needs NVAPI / undervolt availability, which the steps above establish.
            NeutraliseTuningHardwareAfterRecovery();
        }

        /// <summary>Raw IA32_THERM_STATUS through this page's own MSR handle, or null when there is none. Read only.</summary>
        public ulong? ReadCpuThermStatus() => _msrAccess is { IsAvailable: true } msr ? msr.ReadThermStatusRaw() : null;

        /// <summary>Raw AMD SMU power table for the diagnostics export. Null without an AMD provider. Reads only.</summary>
        public string? DescribeAmdPmTable() => (_undervoltService?.Provider as AmdUndervoltProvider)?.DescribePmTable();

        private void InitializeTccOffset()
        {
            try
            {
                _msrAccess = MsrAccessFactory.Create(_logging);
                if (_msrAccess == null || !_msrAccess.IsAvailable)
                {
                    TccStatus = TccOffsetStatus.CreateUnsupported("No MSR access available (install PawnIO for TCC control)");
                    _msrAccess = null;
                    return;
                }

                var tj = _msrAccess.ReadTjMax();
                var currentOffset = _msrAccess.ReadTccOffset();
                TccStatus = TccOffsetStatus.CreateSupported(tj, currentOffset);
                
                // Enable MSR-based throttling detection in hardware monitoring
                _hardwareMonitoringService?.SetMsrAccess(_msrAccess);

                // Initialize EDP throttling mitigation service
                _edpMitigationService = new EdpThrottlingMitigationService(_msrAccess, _undervoltService, _logging);
                _edpMitigationService.ThrottlingDetected += OnEdpThrottlingDetected;
                _edpMitigationService.MitigationApplied += OnEdpMitigationApplied;
                _edpMitigationService.MitigationRemoved += OnEdpMitigationRemoved;
                _edpMitigationService.Start();

                var savedOffset = _configService.Config.LastTccOffset;
                if (savedOffset.HasValue && savedOffset.Value > 0)
                {
                    if (!ShouldRunStartupHardwareRestore(StartupRestoreCategory.Tuning))
                    {
                        _logging.Warn("Startup tuning restore is disabled - skipping automatic TCC offset reapply");
                    }
                    else if (currentOffset != savedOffset.Value)
                    {
                        _logging.Info($"TCC offset needs restoration: saved {savedOffset.Value}°C differs from current {currentOffset}°C");
                        RunStartupTask(
                            () => ReapplySettingWithRetryAsync(
                                "TCC Offset",
                                () => ReapplySavedTccOffset(savedOffset.Value),
                                maxRetries: 8,
                                initialDelayMs: 1500,
                                maxDelayMs: 8000
                            ),
                            "TCC Offset restore");
                    }
                    else
                    {
                        _logging.Info($"TCC offset already at saved value ({savedOffset.Value}°C), no restoration needed");
                    }
                }
                else
                {
                    _logging.Info("No saved TCC offset to restore (either null or 0)");
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"TCC offset not available: {ex.Message}");
                TccStatus = TccOffsetStatus.CreateUnsupported($"Not supported: {ex.Message}");
                _msrAccess = null;
            }
        }
        
        private void InitializePerCoreOffsets()
        {
            PerCoreOffsets.Clear();
            
            // 24 covers Raptor Lake HX (8P+16E) and Arrow Lake HX; bump if larger dies ship
            const int maxCores = 24;
            
            for (int i = 0; i < maxCores; i++)
            {
                var vm = new PerCoreOffsetViewModel
                {
                    CoreName = $"Core {i}",
                    CoreIndex = i,
                    OffsetMv = RequestedPerCoreOffsets != null && i < RequestedPerCoreOffsets.Length 
                        ? RequestedPerCoreOffsets[i] 
                        : null
                };
                
                // Subscribe to changes
                vm.PropertyChanged += (s, e) => 
                {
                    if (e.PropertyName == nameof(PerCoreOffsetViewModel.OffsetMv))
                    {
                        UpdateRequestedPerCoreOffsets();
                    }
                };
                
                PerCoreOffsets.Add(vm);
            }
        }
        
        private void UpdateRequestedPerCoreOffsets()
        {
            var offsets = new int?[PerCoreOffsets.Count];
            bool hasAnyOffset = false;
            
            for (int i = 0; i < PerCoreOffsets.Count; i++)
            {
                var requestedOffset = PerCoreOffsets[i].OffsetMv;
                offsets[i] = requestedOffset.HasValue
                    ? TuningGuardrails.ClampCpuUndervoltMv(requestedOffset.GetValueOrDefault(), IsAmdCpu)
                    : null;
                if (offsets[i].HasValue)
                    hasAnyOffset = true;
            }
            
            RequestedPerCoreOffsets = hasAnyOffset ? offsets : null;
        }
        
        /// <summary>
        /// Reapply saved TCC offset on startup to maintain temperature limits after reboot.
        /// Throws an exception if the operation fails, enabling retry logic.
        /// </summary>
        private void ReapplySavedTccOffset(int savedOffset)
        {
            if (_msrAccess == null || !TccStatus.IsSupported)
                throw new InvalidOperationException("MSR access not available or TCC not supported");
                
            _logging.Info($"Reapplying saved TCC offset on startup: {savedOffset}°C");
            _msrAccess.SetTccOffset(savedOffset);
            
            // Verify it was applied
            var verifiedOffset = _msrAccess.ReadTccOffset();
            if (verifiedOffset == savedOffset)
            {
                _logging.Info($"✓ TCC offset restored on startup: {savedOffset}°C (effective limit: {TccStatus.TjMax - savedOffset}°C)");
                
                // Update UI on dispatcher thread
                App.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    RequestedTccOffset = savedOffset;
                    TccStatus = TccOffsetStatus.CreateSupported(TccStatus.TjMax, savedOffset);
                });
            }
            else
            {
                throw new InvalidOperationException($"TCC offset verification failed: requested {savedOffset}°C, got {verifiedOffset}°C");
            }
        }
        
        /// <summary>
        /// Helper method to reapply a setting with exponential backoff retry.
        /// This fixes the issue where settings don't survive reboot because WMI/BIOS
        /// may not be ready immediately after Windows login.
        /// </summary>
        /// <param name="settingName">Name of the setting for logging</param>
        /// <param name="applyAction">Action that applies the setting (should throw on failure)</param>
        /// <param name="maxRetries">Maximum number of retry attempts</param>
        /// <param name="initialDelayMs">Initial delay before first attempt</param>
        /// <param name="maxDelayMs">Maximum delay between retries</param>
        private async Task ReapplySettingWithRetryAsync(
            string settingName,
            Action applyAction,
            int maxRetries = 5,
            int initialDelayMs = 1500,
            int maxDelayMs = 5000)
        {
            // Initial delay to let system stabilize after login
            await Task.Delay(initialDelayMs);
            
            int attempt = 0;
            int currentDelay = initialDelayMs;
            
            while (attempt < maxRetries)
            {
                attempt++;
                try
                {
                    applyAction();
                    _logging.Info($"✓ {settingName} restored on attempt {attempt}/{maxRetries}");
                    return; // Success!
                }
                catch (Exception ex)
                {
                    _logging.Warn($"{settingName} restoration attempt {attempt}/{maxRetries} failed: {ex.Message}");
                    
                    if (attempt < maxRetries)
                    {
                        // Exponential backoff with jitter — use Random.Shared to avoid
                        // identical sequences when multiple instances are created on the same tick
                        var jitter = Random.Shared.Next(0, 500);
                        var nextDelay = Math.Min(currentDelay * 2 + jitter, maxDelayMs);
                        _logging.Info($"Retrying {settingName} in {nextDelay}ms...");
                        await Task.Delay(nextDelay);
                        currentDelay = nextDelay;
                    }
                }
            }
            
            _logging.Warn($"× {settingName} restoration failed after {maxRetries} attempts");
        }

        private bool ShouldRunStartupHardwareRestore(StartupRestoreCategory category)
        {
            var config = _configService.Config;
            if (!StartupRestorePolicy.IsEnabled(config, category))
            {
                return false;
            }

            var model = _systemInfoService?.GetSystemInfo().Model ?? string.Empty;
            bool riskyModel = StartupRestorePolicy.IsSensitiveModel(model);

            if (riskyModel && !config.AllowStartupRestoreOnOmen16OrVictus)
            {
                _logging.Warn($"Startup {category} restore blocked on sensitive model '{model}'. Enable AllowStartupRestoreOnOmen16OrVictus to override.");
                return false;
            }

            return true;
        }

        private void RunStartupTask(Func<Task> startupAction, string actionName)
        {
            _ = startupAction().ContinueWith(
                t =>
                {
                    var ex = t.Exception?.GetBaseException();
                    if (ex != null)
                    {
                        _logging.Error($"Startup task '{actionName}' faulted: {ex.Message}", ex);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        private async Task ApplySafeTuningRollbackAsync()
        {
            var applied = new List<string>();
            var skipped = new List<string>();

            TuningRollbackStatusText = "Applying safe rollback...";
            UndervoltLastActionText = "Safe rollback is clearing persisted tuning state...";
            UndervoltLastActionColor = System.Windows.Media.Brushes.SkyBlue;

            try
            {
                var config = _configService.Config;
                int? startupPl1 = _initialPl1Watts > 0 ? _initialPl1Watts : null;
                int? startupPl2 = _initialPl2Watts > 0 ? _initialPl2Watts : null;
                var outcome = TuningRollbackCoordinator.ApplySafeRollback(config, startupPl1, startupPl2);
                _configService.Save(config);

                applied.Add(outcome.ConfigChanged
                    ? $"saved safe startup state ({string.Join(", ", outcome.ChangedAreas)})"
                    : "startup state already safe");

                TryRunTuningRollbackStep(
                    "fan OEM auto",
                    () =>
                    {
                        if (_fanService == null)
                            throw new InvalidOperationException("fan service unavailable");

                        if (!_fanService.RestoreOemAutoControl())
                            throw new InvalidOperationException("controller returned false");
                    },
                    applied,
                    skipped);

                TryRunTuningRollbackStep(
                    "Balanced performance mode",
                    () => SelectPerformanceModeWithoutSave(TuningRollbackCoordinator.SafePerformanceMode),
                    applied,
                    skipped);

                if (GpuPowerBoostAvailable)
                {
                    TryRunTuningRollbackStep(
                        "GPU power Minimum",
                        () =>
                        {
                            GpuPowerBoostLevel = TuningRollbackCoordinator.SafeGpuPowerBoostLevel;
                            ApplyGpuPowerBoost();
                        },
                        applied,
                        skipped);
                }
                else
                {
                    skipped.Add("GPU power boost backend unavailable");
                }

                if (CpuPowerLimitsAvailable && !CpuPowerLimitsLocked)
                {
                    TryRunTuningRollbackStep("CPU PL1/PL2 startup reset", ResetCpuPowerLimits, applied, skipped);
                }
                else
                {
                    skipped.Add(CpuPowerLimitsAvailable ? "CPU power limits locked/read-only" : "CPU power limits unavailable");
                }

                if (TccStatus.IsSupported)
                {
                    TryRunTuningRollbackStep("TCC offset reset", ResetTccOffset, applied, skipped);
                }
                else
                {
                    skipped.Add("TCC offset unavailable");
                }

                RequestedCoreOffset = 0;
                RequestedCacheOffset = 0;
                EnablePerCoreUndervolt = false;
                RequestedPerCoreOffsets = null;
                foreach (var core in PerCoreOffsets)
                {
                    core.OffsetMv = null;
                }

                if (IsUndervoltSupported)
                {
                    try
                    {
                        await ResetUndervoltAsync();
                        applied.Add("CPU undervolt reset");
                    }
                    catch (Exception ex)
                    {
                        skipped.Add($"CPU undervolt reset failed: {ex.Message}");
                        _logging.Warn($"Safe tuning rollback CPU undervolt reset failed: {ex.Message}");
                    }
                }
                else
                {
                    skipped.Add("CPU undervolt backend unavailable");
                    UndervoltLastActionText = "Safe rollback cleared saved undervolt startup state; live CPU undervolt backend unavailable.";
                    UndervoltLastActionColor = System.Windows.Media.Brushes.Gold;
                }

                if (GpuNvapiAvailable && (GpuOcAvailable || GpuPowerLimitAvailable))
                {
                    TryRunTuningRollbackStep("NVIDIA GPU tuning reset", ResetGpuOc, applied, skipped);
                }
                else if (_amdGpuService?.IsAvailable == true)
                {
                    TryRunTuningRollbackStep("AMD GPU tuning reset", ResetAmdGpuOc, applied, skipped);
                }
                else
                {
                    skipped.Add("GPU OC backend unavailable");
                }

                if (AmdPowerLimitsAvailable)
                {
                    TryRunTuningRollbackStep("AMD CPU power defaults", ResetAmdPowerLimits, applied, skipped);
                }
                else if (IsAmdCpu)
                {
                    skipped.Add("AMD CPU power backend unavailable");
                }

                StartupRecoveryNoticeVisible = true;
                StartupRecoveryNoticeText = "Safe tuning rollback applied. Startup tuning state has been normalized to Balanced/Auto defaults; unavailable live hardware backends were skipped.";

                var skippedText = skipped.Count > 0 ? $" Skipped: {string.Join("; ", skipped)}." : string.Empty;
                TuningRollbackStatusText = $"Applied: {string.Join("; ", applied)}.{skippedText}";
                _logging.Info($"Safe tuning rollback completed. Applied=[{string.Join("; ", applied)}], Skipped=[{string.Join("; ", skipped)}]");

                OnPropertyChanged(nameof(CurrentPerformanceModeName));
                OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
                OnPropertyChanged(nameof(GpuOcRequestedChipText));
                OnPropertyChanged(nameof(GpuOcConfirmedChipText));
            }
            catch (Exception ex)
            {
                TuningRollbackStatusText = $"Safe rollback failed: {ex.Message}";
                UndervoltLastActionText = $"Safe rollback failed: {ex.Message}";
                UndervoltLastActionColor = System.Windows.Media.Brushes.OrangeRed;
                _logging.Error($"Safe tuning rollback failed: {ex.Message}", ex);
            }
        }

        private void TryRunTuningRollbackStep(
            string label,
            Action action,
            ICollection<string> applied,
            ICollection<string> skipped)
        {
            try
            {
                action();
                applied.Add(label);
            }
            catch (Exception ex)
            {
                skipped.Add($"{label}: {ex.Message}");
                _logging.Warn($"Safe tuning rollback step '{label}' skipped/failed: {ex.Message}");
            }
        }
        
        private void ApplyTccOffset()
        {
            if (_msrAccess == null)
            {
                _logging.Warn("Cannot apply TCC offset: MSR access not available (install PawnIO)");
                System.Windows.MessageBox.Show(
                    "TCC offset cannot be applied - MSR access not available.\n\n" +
                    "This requires PawnIO driver access (pawnio.eu).\n\n" +
                    "Without MSR access, CPU temperature limits cannot be modified.",
                    "TCC Offset Unavailable",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }
            
            if (!TccStatus.IsSupported)
            {
                _logging.Warn("TCC offset not supported on this CPU");
                return;
            }
                
            try
            {
                // Read current value before change
                var offsetBefore = _msrAccess.ReadTccOffset();
                
                // Apply the new offset
                _msrAccess.SetTccOffset(RequestedTccOffset);
                
                // Read back to verify write succeeded
                var offsetAfter = _msrAccess.ReadTccOffset();
                var newLimit = TccStatus.TjMax - offsetAfter;
                
                if (offsetAfter == RequestedTccOffset)
                {
                    _logging.Info($"✓ TCC offset applied: {offsetAfter}°C (effective limit: {newLimit}°C)");
                    
                    // Save to config for persistence across reboots
                    SaveTccOffsetToConfig(RequestedTccOffset);
                    
                    // Update status
                    TccStatus = TccOffsetStatus.CreateSupported(TccStatus.TjMax, offsetAfter);
                }
                else if (offsetAfter == offsetBefore)
                {
                    _logging.Warn($"× TCC offset write failed - value unchanged at {offsetBefore}°C. " +
                                  "This may indicate HVCI/Secure Boot is blocking MSR writes.");
                    System.Windows.MessageBox.Show(
                        $"TCC offset could not be changed - the value remained at {offsetBefore}°C.\n\n" +
                        "This usually means:\n" +
                        "• Hyper-V/HVCI (Core Isolation) is blocking MSR writes\n" +
                        "• Secure Boot is preventing kernel-mode access\n\n" +
                        "To fix:\n" +
                        "1. Open Windows Security → Device Security → Core Isolation\n" +
                        "2. Disable 'Memory Integrity'\n" +
                        "3. Restart your computer\n\n" +
                        "Or use Intel XTU which has a signed driver.",
                        "TCC Offset Write Failed",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                }
                else
                {
                    _logging.Warn($"⚠ TCC offset partially applied: requested {RequestedTccOffset}°C, " +
                                  $"actual {offsetAfter}°C (was {offsetBefore}°C)");
                    // Still update UI with actual value
                    TccStatus = TccOffsetStatus.CreateSupported(TccStatus.TjMax, offsetAfter);
                }
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to apply TCC offset: {ex.Message}", ex);
                System.Windows.MessageBox.Show(
                    $"Failed to apply TCC offset: {ex.Message}\n\n" +
                    "Ensure you have MSR access via PawnIO.",
                    "TCC Offset Error",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        }
        
        private void SaveTccOffsetToConfig(int offset)
        {
            try
            {
                var config = _configService.Config;
                config.LastTccOffset = offset;
                _configService.Save(config);
                _logging.Info($"TCC offset saved to config: {offset}°C");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save TCC offset to config: {ex.Message}");
            }
        }
        
        private void ResetTccOffset()
        {
            if (_msrAccess == null || !TccStatus.IsSupported)
                return;
                
            try
            {
                _msrAccess.SetTccOffset(0);
                RequestedTccOffset = 0;
                _logging.Info("TCC offset reset to 0 (no temperature limit)");
                
                // Refresh status
                TccStatus = TccOffsetStatus.CreateSupported(TccStatus.TjMax, 0);
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to reset TCC offset: {ex.Message}", ex);
            }
        }

        // ==========================================
        // CPU Power Limits (PL1/PL2) Methods
        // ==========================================

        private void InitializeCpuPowerLimits()
        {
            bool is8d2fIntelCoreUltra = IsIntelCoreUltraOn8d2f();

            if (_msrAccess == null || !_msrAccess.IsAvailable)
            {
                CpuPowerLimitsAvailable = false;
                CpuPowerLimitsStatus = "No MSR access (install PawnIO for power limit control)";
                CpuPowerLimitsLocked = true;
                return;
            }

            try
            {
                var (pl1, pl2, pl1Enabled, pl2Enabled, isLocked) = _msrAccess.GetPowerLimitStatus();
                
                CurrentPl1Watts = pl1;
                CurrentPl2Watts = pl2;
                CpuPl1Watts = (int)Math.Round(pl1);
                CpuPl2Watts = (int)Math.Round(pl2);
                CpuPowerLimitsLocked = isLocked;

                // Capture startup baseline once so ResetCpuPowerLimits can restore the
                // actual BIOS-reported values rather than hardcoded Intel-mobile guesses.
                if (_initialPl1Watts == 0 && pl1 > 0)
                {
                    _initialPl1Watts = CpuPl1Watts;
                    _initialPl2Watts = CpuPl2Watts;
                }

                if (pl1 <= 0 && pl2 <= 0)
                {
                    CpuPowerLimitsAvailable = true;
                    CpuPowerLimitsLocked = true;
                    CpuPl1Watts = Math.Max(CpuPl1Watts, 15);
                    CpuPl2Watts = Math.Max(CpuPl2Watts, 25);
                    CpuPowerLimitsStatus = is8d2fIntelCoreUltra
                        ? "MSR package limits unavailable on 8D2F Intel path - use OMEN/OGH mode policy control"
                        : "MSR package limits unavailable - HP firmware may require OMEN performance modes/Unleashed mode";
                    _logging.Warn(is8d2fIntelCoreUltra
                        ? "CPU power limit MSR readback returned 0W/0W on 8D2F Intel Core Ultra path; treating direct PL1/PL2 sliders as firmware-managed while allowing OMEN/OGH mode policy control"
                        : "CPU power limit MSR readback returned 0W/0W; treating direct PL1/PL2 sliders as unavailable instead of projecting writable limits");
                    return;
                }

                if (isLocked)
                {
                    CpuPowerLimitsAvailable = true;
                    CpuPowerLimitsStatus = is8d2fIntelCoreUltra
                        ? $"⚠️ BIOS Locked - Read-only (PL1: {pl1:F0}W, PL2: {pl2:F0}W). Mode policy still applies via OMEN/OGH"
                        : $"⚠️ BIOS Locked - Read-only (PL1: {pl1:F0}W, PL2: {pl2:F0}W)";
                    _logging.Warn(is8d2fIntelCoreUltra
                        ? "CPU power limits are BIOS-locked on 8D2F Intel Core Ultra path; direct PL1/PL2 writes disabled while OMEN/OGH mode policy remains available"
                        : "CPU power limits are locked by BIOS - cannot modify until next reboot");
                }
                else
                {
                    CpuPowerLimitsAvailable = true;
                    CpuPowerLimitsStatus = $"✓ Available (PL1: {pl1:F0}W, PL2: {pl2:F0}W)";
                    _logging.Info($"CPU power limits initialized: PL1={pl1:F0}W, PL2={pl2:F0}W, Locked={isLocked}");
                }

                // Set reasonable max limits based on current values
                CpuPl1Max = Math.Max(115, (int)(pl1 * 1.5));
                CpuPl2Max = Math.Max(175, (int)(pl2 * 1.5));
            }
            catch (Exception ex)
            {
                CpuPowerLimitsAvailable = false;
                CpuPowerLimitsStatus = $"Error: {ex.Message}";
                CpuPowerLimitsLocked = true;
                _logging.Warn($"Failed to initialize CPU power limits: {ex.Message}");
            }
        }

        private void RefreshCpuPowerLimits()
        {
            InitializeCpuPowerLimits();
            OnPropertyChanged(nameof(CpuPowerLimitsStatus));
            OnPropertyChanged(nameof(CurrentPl1Text));
            OnPropertyChanged(nameof(CurrentPl2Text));
        }

        private void ApplyCpuPowerLimits()
        {
            if (_msrAccess == null)
            {
                _logging.Warn("Cannot apply CPU power limits: MSR access not available");
                System.Windows.MessageBox.Show(
                    "CPU power limits cannot be applied - MSR access not available.\n\n" +
                    "Install PawnIO driver from pawnio.eu to enable power limit control.",
                    "Power Limits Unavailable",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (CpuPowerLimitsLocked)
            {
                _logging.Warn("Cannot apply CPU power limits: locked by BIOS");
                System.Windows.MessageBox.Show(
                    "CPU power limits are locked by BIOS and cannot be modified.\n\n" +
                    "This lock is set during boot and persists until the next restart.\n" +
                    "Some laptops may require specific BIOS settings or Unleashed Mode to unlock.\n\n" +
                    "If you are on OMEN 16-am0xxx (8D2F) Intel Core Ultra, direct PL1/PL2 sliders may stay locked while OMEN/OGH performance mode policy still works.",
                    "Power Limits Locked",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            try
            {
                // Ensure PL2 >= PL1
                int pl1 = CpuPl1Watts;
                int pl2 = Math.Max(CpuPl2Watts, pl1);

                _logging.Info($"Applying CPU power limits: PL1={pl1}W, PL2={pl2}W");
                
                bool success = _msrAccess.SetPowerLimits(pl1, pl2);
                
                if (success)
                {
                    // Verify the write
                    var (newPl1, newPl2, _, _, _) = _msrAccess.GetPowerLimitStatus();
                    CurrentPl1Watts = newPl1;
                    CurrentPl2Watts = newPl2;
                    
                    _logging.Info($"✓ CPU power limits applied: PL1={newPl1:F0}W, PL2={newPl2:F0}W");
                    CpuPowerLimitsStatus = $"✓ Applied (PL1: {newPl1:F0}W, PL2: {newPl2:F0}W)";

                    // Save to config
                    SaveCpuPowerLimitsToConfig(pl1, pl2);
                }
                else
                {
                    _logging.Warn("CPU power limits write returned false - may be locked");
                    System.Windows.MessageBox.Show(
                        "Failed to apply CPU power limits.\n\n" +
                        "The BIOS may have locked the MSR registers during boot.",
                        "Power Limits Failed",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to apply CPU power limits: {ex.Message}", ex);
                System.Windows.MessageBox.Show(
                    $"Error applying CPU power limits: {ex.Message}",
                    "Power Limits Error",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        }

        private bool IsIntelCoreUltraOn8d2f()
        {
            var sysInfo = _systemInfoService?.GetSystemInfo();
            if (sysInfo == null)
            {
                return false;
            }

            var productId = (sysInfo.ProductName ?? string.Empty).Trim();
            var cpuName = sysInfo.CpuName ?? string.Empty;
            var cpuVendor = sysInfo.CpuVendor ?? string.Empty;
            var isIntel = cpuVendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                          cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase);
            var isCoreUltra = cpuName.Contains("Core Ultra", StringComparison.OrdinalIgnoreCase);

            return string.Equals(productId, "8D2F", StringComparison.OrdinalIgnoreCase) && isIntel && isCoreUltra;
        }

        private void ResetCpuPowerLimits()
        {
            if (_msrAccess == null || CpuPowerLimitsLocked)
                return;

            try
            {
                // Restore the values read from hardware at startup rather than using
                // hardcoded Intel-mobile guesses (45W/65W is wrong for many H-series
                // CPUs and meaningless for AMD). Fall back to hardcoded values only
                // when the initial read returned 0 (e.g. firmware locked on first boot).
                int defaultPl1 = _initialPl1Watts > 0 ? _initialPl1Watts : 45;
                int defaultPl2 = _initialPl2Watts > 0 ? _initialPl2Watts : 65;

                _logging.Info($"Resetting CPU power limits to startup-read values: PL1={defaultPl1}W, PL2={defaultPl2}W");
                _msrAccess.SetPowerLimits(defaultPl1, defaultPl2);

                CpuPl1Watts = defaultPl1;
                CpuPl2Watts = defaultPl2;

                var (newPl1, newPl2, _, _, _) = _msrAccess.GetPowerLimitStatus();
                CurrentPl1Watts = newPl1;
                CurrentPl2Watts = newPl2;
                CpuPowerLimitsStatus = $"✓ Reset to startup values (PL1: {newPl1:F0}W, PL2: {newPl2:F0}W)";

                _logging.Info($"CPU power limits reset to startup-read values (PL1={defaultPl1}W, PL2={defaultPl2}W)");
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to reset CPU power limits: {ex.Message}", ex);
            }
        }

        private void SaveCpuPowerLimitsToConfig(int pl1, int pl2)
        {
            try
            {
                var config = _configService.Config;
                config.LastCpuPl1Watts = pl1;
                config.LastCpuPl2Watts = pl2;
                _configService.Save(config);
                _logging.Info($"CPU power limits saved to config: PL1={pl1}W, PL2={pl2}W");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save CPU power limits to config: {ex.Message}");
            }
        }

        private void RefreshGpuPowerPill()
        {
            var text = _latestGpuPowerWatts > 0
                ? $"Full power • {_latestGpuPowerWatts:F0}W"
                : "Full power • waiting for telemetry";
            GpuFullPowerText = text;
        }

        private void OnMonitoringSampleUpdated(object? sender, MonitoringSample sample)
        {
            _latestGpuPowerWatts = sample.GpuPowerWatts;

            if (!IsGpuFullPowerActive)
                return;

            App.Current?.Dispatcher?.BeginInvoke(RefreshGpuPowerPill);
        }
        
        private void DetectGpuPowerBoost()
        {
            // HP Victus models generally do not expose custom TGP/PPAB control via BIOS.
            // Probing WMI on Victus can still return non-null values (shared BIOS bridge),
            // which would incorrectly enable the GPU Power Boost UI and produce API errors on
            // apply — this blanket deny was added in v3.2.0 to fix exactly that (GitHub #89).
            //
            // However, applying it unconditionally made ModelCapabilities.SupportsGpuPowerBoost
            // dead code for *every* Victus board: even a field-verified entry declaring support
            // could never take effect, because this check ran first and returned early. That also
            // put this gate at odds with DeviceCapabilities.ShowGpuPowerBoost, which does consult
            // the model database — so diagnostics could report "Show GPU Power Boost: Yes" for a
            // board where the feature was in fact hard-disabled here (Discord report, board 8A25).
            //
            // Resolution: the blanket deny remains the default for Victus, but an explicit
            // per-model SupportsGpuPowerBoost=true opt-in now wins. No Victus entry sets that flag
            // today, so current behavior is unchanged on every shipping board; the flag simply
            // becomes meaningful again once a board's support is confirmed by field evidence.
            var sysInfo = _systemInfoService?.GetSystemInfo();
            if (sysInfo?.IsHpVictus == true)
            {
                if (ModelCapabilityDatabase.VictusBlocksGpuPowerBoost(sysInfo))
                {
                    GpuPowerBoostAvailable = false;
                    GpuPowerBoostStatus = "Not supported — HP Victus BIOS does not expose custom TGP/PPAB control";
                    _logging.Info("GPU Power Boost: skipped — HP Victus does not support WMI TGP/PPAB control");
                    return;
                }

                _logging.Info($"GPU Power Boost: Victus blanket deny overridden by model database opt-in for '{sysInfo.Model}' — continuing with WMI probe");
            }

            // Check if user has a saved preference - don't overwrite it
            var savedLevel = _configService.Config.LastGpuPowerBoostLevel;
            var hasSavedPreference = !string.IsNullOrEmpty(savedLevel) && GpuPowerBoostLevels.Contains(savedLevel);
            
            // Try WMI BIOS first (preferred)
            if (_wmiBios != null && _wmiBios.IsAvailable)
            {
                var gpuPower = _wmiBios.GetGpuPowerDetailed();
                if (gpuPower.HasValue)
                {
                    GpuPowerBoostAvailable = true;

                    // Detect current state for status display
                    string detectedLevel;
                    if (gpuPower.Value.customTgp && gpuPower.Value.ppabLevel >= 2)
                    {
                        detectedLevel = "Extended";
                    }
                    else if (gpuPower.Value.customTgp && gpuPower.Value.ppabLevel >= 1)
                    {
                        detectedLevel = "Maximum";
                    }
                    else if (gpuPower.Value.customTgp)
                    {
                        detectedLevel = "Medium";
                    }
                    else
                    {
                        detectedLevel = "Minimum";
                    }
                    
                    // Only update level if user has no saved preference
                    if (!hasSavedPreference)
                    {
                        GpuPowerBoostLevel = detectedLevel;
                    }

                    // GitHub #159: when a saved preference exists but doesn't match what's
                    // actually on the hardware right now (e.g. startup restore is disabled, or a
                    // reapply attempt failed), the level selector still shows the saved value -
                    // make the status text say so explicitly instead of just naming the detected
                    // level, so this doesn't read as "Maximum is active" when it isn't yet.
                    GpuPowerBoostStatus = (hasSavedPreference && !string.Equals(detectedLevel, savedLevel, StringComparison.OrdinalIgnoreCase))
                        ? $"{detectedLevel} (detected via WMI; saved preference '{savedLevel}' not yet applied)"
                        : $"{detectedLevel} (detected via WMI)";
                    _logging.Info($"✓ GPU Power Boost available via WMI BIOS. Detected: {detectedLevel}, User pref: {savedLevel ?? "none"}");
                    return;
                }
                else
                {
                    _logging.Info("WMI BIOS available but GetGpuPower returned null - trying EC fallback");
                }
            }
            
            // Fallback: Try OGH proxy (for systems where WMI BIOS commands fail)
            if (_oghProxy != null && _oghProxy.Status.WmiAvailable)
            {
                var (success, level, levelName) = _oghProxy.GetGpuPowerLevel();
                if (success)
                {
                    GpuPowerBoostAvailable = true;
                    var mappedLevel = level switch
                    {
                        0 => "Minimum",
                        1 => "Medium",
                        2 => "Maximum",
                        3 => "Extended",
                        _ => levelName
                    };
                    
                    if (!hasSavedPreference)
                    {
                        GpuPowerBoostLevel = mappedLevel;
                    }
                    GpuPowerBoostStatus = $"{mappedLevel} (detected via OGH)";
                    _logging.Info($"✓ GPU Power Boost available via OGH. Detected: {mappedLevel}, User pref: {savedLevel ?? "none"}");
                    return;
                }
                
                _logging.Warn("GPU Power Boost: OGH WMI exists but GetGpuPowerLevel() failed");
            }
            
            // Fallback: Try EC-based detection for OMEN 17-ck2xxx models with RTX 4090
            if (_ecAccess != null && _ecAccess.IsAvailable)
            {
                var model = _systemInfoService?.GetSystemInfo().Model ?? "Unknown";
                _logging.Info($"Checking EC-based GPU boost for model: {model}");
                
                if (model.Contains("OMEN", StringComparison.OrdinalIgnoreCase) || 
                    model.Contains("17-ck", StringComparison.OrdinalIgnoreCase) ||
                    model.Contains("16-wd", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var perfMode = _ecOperationCoordinator.Execute(
                            "SystemControlViewModel",
                            "DetectGpuBoost.ReadPerformanceMode",
                            () => _ecAccess.ReadByte(0xCE));
                        _logging.Info($"EC performance mode register 0xCE = 0x{perfMode:X2}");
                        
                        GpuPowerBoostAvailable = true;
                        
                        // EC register 0xCE maps to performance mode, not GPU boost directly
                        // We still allow GPU boost control via EC even if current mode is 0
                        // Only update level if user has no saved preference
                        if (!hasSavedPreference)
                        {
                            GpuPowerBoostLevel = perfMode switch
                            {
                                0 => "Minimum",
                                1 => "Minimum",
                                2 => "Medium",
                                3 => "Maximum",
                                _ => "Medium"
                            };
                        }
                        GpuPowerBoostStatus = $"EC mode 0x{perfMode:X2} (experimental) - User setting will be applied";
                        _logging.Info($"✓ GPU Power Boost enabled via EC. EC=0x{perfMode:X2}, User pref: {savedLevel ?? "none"}");
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logging.Warn($"EC GPU boost detection failed: {ex.Message}");
                    }
                }
            }
            
            // Neither backend functional - but don't override if already enabled by a successful apply
            if (!GpuPowerBoostAvailable)
            {
                GpuPowerBoostAvailable = false;
                GpuPowerBoostStatus = "Not available on this model";
                _logging.Info("GPU Power Boost: No functional backend found");
            }
            else
            {
                _logging.Info("GPU Power Boost: Detection failed but already enabled by prior successful apply");
            }
        }
        
        /// <summary>
        /// Read back GPU power bits from BIOS and check if they match the requested level.
        /// Returns false if the BIOS accepted the command but the hardware state didn't change,
        /// which indicates the BIOS silently ignores the command on this hardware.
        /// </summary>
        private bool VerifyGpuPowerReadback(HpWmiBios.GpuPowerLevel requestedLevel)
        {
            try
            {
                // Use GetGpuPowerDetailed() so ppabLevel (integer) is available.
                // GetGpuPower() only returns ppab as bool, making Extended and Maximum
                // indistinguishable — hardware stuck at Maximum while Extended was requested
                // would incorrectly pass the old bool check.
                var current = _wmiBios?.GetGpuPowerDetailed();
                if (!current.HasValue)
                {
                    // Cannot read back — assume success to avoid false negatives
                    _logging.Debug("GPU power readback: GetGpuPowerDetailed returned null — skipping verification");
                    return true;
                }

                bool expectedCustomTgp = requestedLevel != HpWmiBios.GpuPowerLevel.Minimum;

                // Map requested level to the minimum acceptable ppabLevel integer.
                // Maximum  → ppabLevel >= 1
                // Extended3 → ppabLevel >= 2
                // Extended4 → ppabLevel >= 3
                // All others (Minimum/Medium) → ppabLevel == 0
                int expectedPpabLevel = requestedLevel switch
                {
                    HpWmiBios.GpuPowerLevel.Maximum   => 1,
                    HpWmiBios.GpuPowerLevel.Extended3 => 2,
                    HpWmiBios.GpuPowerLevel.Extended4 => 3,
                    _                                 => 0
                };

                bool customTgpOk = current.Value.customTgp == expectedCustomTgp;
                bool ppabOk = expectedPpabLevel == 0
                    ? current.Value.ppabLevel == 0
                    : current.Value.ppabLevel >= expectedPpabLevel;

                _logging.Info($"GPU power readback: customTgp={current.Value.customTgp} (expected={expectedCustomTgp}), ppabLevel={current.Value.ppabLevel} (expected>={expectedPpabLevel}), dState={current.Value.dState}");

                if (!customTgpOk || !ppabOk)
                {
                    _logging.Warn($"GPU power readback mismatch: customTgp match={customTgpOk}, ppabLevel match={ppabOk}");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                _logging.Warn($"GPU power readback check failed: {ex.Message}");
                return true; // Assume success on exception — don't false-alarm
            }
        }

        /// <summary>
        /// Selects a level and sends it to the firmware, for the General cards and tray profiles. They used to change
        /// and save only the level shown, which the firmware first received at the next start (PR #302, Kenyi001).
        /// </summary>
        public void SelectAndApplyGpuPowerBoost(string level)
        {
            if (!GpuPowerBoostAvailable || !GpuPowerBoostLevels.Contains(level)) return;
            GpuPowerBoostLevel = level;
            // No EC fallback here: that experimental path stays behind the explicit Apply button.
            if (_wmiBios?.IsAvailable == true) ApplyGpuPowerBoost(firmwareOnly: true);
        }

        private void ApplyGpuPowerBoost(bool firmwareOnly = false)
        {
            // Try WMI BIOS first (preferred)
            if (_wmiBios != null && _wmiBios.IsAvailable)
            {
                var level = HpWmiBios.ParseGpuPowerLevel(GpuPowerBoostLevel);

                if (_wmiBios.SetGpuPower(level))
                {
                    // Post-success readback: BIOS may accept the command (return code 0) but silently
                    // ignore it on some hardware. Verify the bits actually changed.
                    bool readbackMatch = VerifyGpuPowerReadback(level);

                    var baseStatus = GpuPowerBoostLevel switch
                    {
                        "Minimum" => "✓ Minimum (Base TGP only)",
                        "Medium" => "✓ Medium (Custom TGP enabled)",
                        "Maximum" => "✓ Maximum (Custom TGP + Dynamic Boost +15W)",
                        "Extended" => "✓ Extended (PPAB+ for RTX 5080, +25W if supported)",
                        _ => "Applied"
                    };

                    if (!readbackMatch)
                    {
                        // BIOS accepted the command but hardware state didn't change — surface this clearly.
                        _logging.Warn($"⚠️ GPU power command accepted by BIOS but readback shows no change. This BIOS may not support WMI GPU power control (BIOS WMI reliability may be degraded).");
                        GpuPowerBoostStatus = "⚠️ Command sent but GPU power may not have changed (BIOS WMI degraded)";
                        // Still save so it re-attempts on next launch
                        SaveGpuPowerBoostToConfig();
                        return;
                    }

                    // If NVAPI power limits are writable, include the fine-tuning layer.
                    // Deliberately checks GpuPowerLimitAvailable here, not GpuNvapiAvailable -
                    // the latter only means NVAPI itself initialized (GPU detected via NVAPI),
                    // not that power-limit writes are actually supported. GitHub #159 showed a
                    // board where NVAPI was available but SupportsPowerLimit was false, and this
                    // branch's previous GpuNvapiAvailable check still printed "NVAPI power limits
                    // available" - misleading, since none were.
                    if (GpuPowerLimitAvailable && GpuPowerLimitPercent != 100)
                    {
                        GpuPowerBoostStatus = $"{baseStatus} + NVAPI {GpuPowerLimitPercent}% limit";
                    }
                    else if (GpuPowerLimitAvailable)
                    {
                        GpuPowerBoostStatus = $"{baseStatus} (NVAPI power limits available)";
                    }
                    else
                    {
                        GpuPowerBoostStatus = baseStatus;
                    }

                    _logging.Info($"✓ GPU Power Boost set to: {GpuPowerBoostLevel} via WMI BIOS");
                    
                    // Save to config for persistence (note: may still reset after sleep/reboot on some models)
                    SaveGpuPowerBoostToConfig();
                    return;
                }
            }
            
            if (firmwareOnly)
            {
                GpuPowerBoostStatus = "Failed - the firmware refused this level";
                _logging.Warn($"GPU Power Boost {GpuPowerBoostLevel}: the firmware refused the command");
                return;
            }

            // Fallback: Try OGH proxy
            if (_oghProxy != null && _oghProxy.Status.WmiAvailable)
            {
                var levelValue = GpuPowerBoostLevel switch
                {
                    "Minimum" => 0,
                    "Medium" => 1,
                    "Maximum" => 2,
                    "Extended" => 3,  // Try extended value for OGH
                    _ => 1
                };
                
                if (_oghProxy.SetGpuPowerLevel(levelValue))
                {
                    GpuPowerBoostStatus = GpuPowerBoostLevel switch
                    {
                        "Minimum" => "✓ Minimum (Base TGP only, via OGH)",
                        "Medium" => "✓ Medium (Custom TGP, via OGH)",
                        "Maximum" => "✓ Maximum (Dynamic Boost, via OGH)",
                        "Extended" => "✓ Extended (PPAB+, via OGH)",
                        _ => "Applied via OGH"
                    };
                    _logging.Info($"✓ GPU Power Boost set to: {GpuPowerBoostLevel} via OGH");
                    
                    // Save to config for persistence
                    SaveGpuPowerBoostToConfig();
                    return;
                }
            }

            // Fallback: Try EC-based GPU boost (experimental, model-specific)
            // NOTE: EC registers for PPAB vary by laptop model and are not publicly documented
            // This is a placeholder for future model-specific implementations
            if (TryApplyEcGpuBoost())
            {
                GpuPowerBoostStatus = GpuPowerBoostLevel switch
                {
                    "Minimum" => "✓ Minimum (Base TGP, via EC)",
                    "Medium" => "✓ Medium (Custom TGP, via EC)",
                    "Maximum" => "✓ Maximum (Dynamic Boost +15W, via EC)",
                    _ => "Applied via EC"
                };
                _logging.Info($"✓ GPU Power Boost set to: {GpuPowerBoostLevel} via EC (experimental)");

                // Save to config for persistence
                SaveGpuPowerBoostToConfig();
                return;
            }

            // "Extended" has no EC fallback (see TryApplyEcGpuBoost) - its register value is
            // identical to Maximum, so there is nothing distinct to fall back to. Say so
            // instead of the generic message, which read as if EC support were simply missing.
            GpuPowerBoostStatus = string.Equals(GpuPowerBoostLevel, "Extended", StringComparison.OrdinalIgnoreCase)
                ? "Not available - this BIOS doesn't apply Extended via WMI, and no distinct EC fallback level exists beyond Maximum"
                : "Failed - WMI/EC commands not supported on this model";
            _logging.Warn($"Failed to set GPU Power Boost to: {GpuPowerBoostLevel} - WMI and EC methods unavailable");
        }

        /// <summary>
        /// Try to apply GPU power boost via EC registers (experimental, model-specific)
        /// This implementation attempts common PPAB registers for OMEN 17-ck2xxx series
        /// </summary>
        private bool TryApplyEcGpuBoost()
        {
            _logging.Info("TryApplyEcGpuBoost() called - attempting EC-based GPU boost");
            
            if (_ecAccess == null || !_ecAccess.IsAvailable)
            {
                _logging.Info("EC access not available for GPU boost");
                return false;
            }

            // Get system model to determine register map
            var model = _systemInfoService?.GetSystemInfo().Model ?? "Unknown";
            _logging.Info($"Attempting EC-based GPU boost for model: {model}");

            // OMEN laptop models that support EC-based performance/GPU control
            if (model.Contains("OMEN", StringComparison.OrdinalIgnoreCase) || 
                model.Contains("17-ck", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("16-wd", StringComparison.OrdinalIgnoreCase))
            {
                _logging.Info("Model matches OMEN laptop, proceeding with EC boost implementation");

                // Register 0xCE only has 4 values (Quiet/Default/Performance/Extreme), and
                // "Extreme" is already what "Maximum" maps to below - there is no distinct
                // value left to represent "Extended". Writing 0xCE=3 here and calling it
                // "Extended via EC" would claim a boost this register cannot deliver: real
                // field logs (GitHub #159, board 8A44) show this path firing after a failed
                // WMI Extended attempt and reporting "success" while only re-writing (or
                // no-oping on) the exact same register value Maximum already uses. Refuse
                // instead of claiming a result this fallback can't produce.
                if (string.Equals(GpuPowerBoostLevel, "Extended", StringComparison.OrdinalIgnoreCase))
                {
                    _logging.Info("EC GPU boost fallback has no register value distinct from Maximum for 'Extended' - refusing rather than falsely claiming it applied");
                    return false;
                }

                try
                {
                    return _ecOperationCoordinator.Execute(
                        "SystemControlViewModel",
                        "ApplyEcGpuBoost",
                        () =>
                        {
                    // Register 0xCE: Performance mode (controls PPAB/GPU power)
                    // Values: 0=Quiet, 1=Default, 2=Performance, 3=Extreme (enables PPAB +15W boost)
                    var currentMode = _ecAccess.ReadByte(0xCE);
                    _logging.Info($"Current performance mode register 0xCE: 0x{currentMode:X2}");

                    // Map our GPU boost level to EC performance mode value
                    byte targetMode = GpuPowerBoostLevel switch
                    {
                        "Minimum" => 0,      // Quiet - no boost
                        "Medium" => 2,       // Performance - some boost
                        "Maximum" => 3,      // Extreme - full PPAB +15W
                        _ => 2
                    };

                    if (currentMode != targetMode)
                    {
                        _ecAccess.WriteByte(0xCE, targetMode);
                        _logging.Info($"Set performance mode to 0x{targetMode:X2} for {GpuPowerBoostLevel} boost");
                        
                        // Verify the change
                        System.Threading.Thread.Sleep(50); // Small delay for EC to process
                        var newMode = _ecAccess.ReadByte(0xCE);
                        if (newMode == targetMode)
                        {
                            _logging.Info($"✓ Performance mode set to 0x{targetMode:X2} successfully");
                            return true;
                        }
                        else
                        {
                            _logging.Warn($"Failed to set performance mode, wrote 0x{targetMode:X2} but read 0x{newMode:X2}");
                            // Return true anyway if value changed at all - some laptops may limit values
                            if (newMode != currentMode)
                            {
                                _logging.Info($"Performance mode changed from 0x{currentMode:X2} to 0x{newMode:X2}");
                                return true;
                            }
                        }
                    }
                    else
                    {
                        _logging.Info($"Performance mode already at 0x{targetMode:X2}");
                        return true;
                    }

                    return false;
                        });
                }
                catch (Exception ex)
                {
                    _logging.Error($"EC GPU boost failed: {ex.Message}");
                    return false;
                }
            }
            else
            {
                _logging.Info($"EC GPU boost not implemented for model: {model}");
                return false;
            }
        }
        
        /// <summary>
        /// Reapply the saved GPU Power Boost level on startup.
        /// This is called after a delay to ensure WMI/BIOS is ready.
        /// <summary>
        /// Reapply saved GPU Power Boost level on startup.
        /// Throws an exception if the operation fails, enabling retry logic.
        /// </summary>
        private void ReapplySavedGpuPowerBoost(string savedLevel)
        {
            if (ModelCapabilityDatabase.VictusBlocksGpuPowerBoost(_systemInfoService?.GetSystemInfo()))
            {
                _logging.Info("GPU Power Boost: saved level not reapplied, HP Victus does not support it");
                return;
            }

            _logging.Info($"Reapplying saved GPU Power Boost level on startup: {savedLevel}");
            
            // Try WMI BIOS first
            if (_wmiBios != null && _wmiBios.IsAvailable)
            {
                var level = savedLevel switch
                {
                    "Minimum" => HpWmiBios.GpuPowerLevel.Minimum,
                    "Medium" => HpWmiBios.GpuPowerLevel.Medium,
                    "Maximum" => HpWmiBios.GpuPowerLevel.Maximum,
                    "Extended" => HpWmiBios.GpuPowerLevel.Extended3,
                    _ => HpWmiBios.GpuPowerLevel.Medium
                };

                if (_wmiBios.SetGpuPower(level))
                {
                    bool readbackOk = VerifyGpuPowerReadback(level);
                    _logging.Info($"✓ GPU Power Boost reapplied on startup: {savedLevel} via WMI BIOS (readback={readbackOk})");
                    
                    // Update status on UI thread
                    App.Current?.Dispatcher?.BeginInvoke(() =>
                    {
                        GpuPowerBoostAvailable = true;
                        GpuPowerBoostLevel = savedLevel;
                        GpuPowerBoostStatus = readbackOk
                            ? savedLevel switch
                            {
                                "Minimum" => "✓ Minimum (Base TGP only) - Restored",
                                "Medium" => "✓ Medium (Custom TGP) - Restored",
                                "Maximum" => "✓ Maximum (Dynamic Boost) - Restored",
                                "Extended" => "✓ Extended (PPAB+) - Restored",
                                _ => $"✓ {savedLevel} - Restored"
                            }
                            : "⚠️ GPU power restore attempted but BIOS readback shows no change";
                    });
                    return;
                }
            }
            
            // Fallback: Try OGH proxy
            if (_oghProxy != null && _oghProxy.Status.WmiAvailable)
            {
                var levelValue = savedLevel switch
                {
                    "Minimum" => 0,
                    "Medium" => 1,
                    "Maximum" => 2,
                    "Extended" => 3,
                    _ => 1
                };
                
                if (_oghProxy.SetGpuPowerLevel(levelValue))
                {
                    _logging.Info($"✓ GPU Power Boost reapplied on startup: {savedLevel} via OGH");
                    
                    App.Current?.Dispatcher?.BeginInvoke(() =>
                    {
                        GpuPowerBoostAvailable = true;
                        GpuPowerBoostLevel = savedLevel;
                        GpuPowerBoostStatus = $"✓ {savedLevel} (via OGH) - Restored";
                    });
                    return;
                }
            }
            
            // Fallback: Try EC-based GPU boost for OMEN models
            if (_ecAccess != null && _ecAccess.IsAvailable)
            {
                var model = _systemInfoService?.GetSystemInfo().Model ?? "Unknown";
                if (model.Contains("OMEN", StringComparison.OrdinalIgnoreCase) || 
                    model.Contains("17-ck", StringComparison.OrdinalIgnoreCase) ||
                    model.Contains("16-wd", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        // EC register 0xCE controls performance mode which affects GPU power
                        // 0=Quiet, 1=Default, 2=Performance, 3=Extreme (enables PPAB)
                        byte ecValue = savedLevel switch
                        {
                            "Minimum" => 0,
                            "Medium" => 2,
                            "Maximum" => 3,  // Extreme mode enables PPAB +15W
                            "Extended" => 3,
                            _ => 2
                        };
                        
                        var readBack = _ecOperationCoordinator.Execute(
                            "SystemControlViewModel",
                            "ReapplyEcGpuBoost",
                            () =>
                            {
                                _ecAccess.WriteByte(0xCE, ecValue);
                                return _ecAccess.ReadByte(0xCE);
                            });
                        
                        if (readBack == ecValue)
                        {
                            _logging.Info($"✓ GPU Power Boost reapplied on startup: {savedLevel} via EC (0xCE={ecValue})");
                            
                            App.Current?.Dispatcher?.BeginInvoke(() =>
                            {
                                GpuPowerBoostAvailable = true;
                                GpuPowerBoostLevel = savedLevel;
                                GpuPowerBoostStatus = savedLevel switch
                                {
                                    "Minimum" => "✓ Minimum (Base TGP, via EC) - Restored",
                                    "Medium" => "✓ Medium (Custom TGP, via EC) - Restored",
                                    "Maximum" => "✓ Maximum (Dynamic Boost +15W, via EC) - Restored",
                                    "Extended" => "✓ Extended (PPAB+ +25W, via EC) - Restored",
                                    _ => $"✓ {savedLevel} (via EC) - Restored"
                                };
                            });
                            return;
                        }
                        else
                        {
                            _logging.Warn($"EC GPU boost write verification failed: wrote 0x{ecValue:X2}, read 0x{readBack:X2}");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logging.Warn($"EC GPU boost failed: {ex.Message}");
                    }
                }
            }
            
            // Neither WMI nor OGH nor EC succeeded - throw to trigger retry
            throw new InvalidOperationException("GPU Power Boost restoration failed - all backends unavailable or returned failure");
        }
        
        private void SaveGpuPowerBoostToConfig()
        {
            try
            {
                var config = _configService.Config;
                config.LastGpuPowerBoostLevel = GpuPowerBoostLevel;
                _configService.Save(config);
                _logging.Info($"GPU Power Boost level saved to config: {GpuPowerBoostLevel}");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save GPU Power Boost level to config: {ex.Message}");
            }
        }
        
        private void SavePerformanceModeToConfig(string modeName)
        {
            try
            {
                var config = _configService.Config;
                config.LastPerformanceModeName = modeName;
                _configService.Save(config);
                _logging.Info($"Performance mode saved to config: {modeName}");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save performance mode to config: {ex.Message}");
            }
        }

        public static IReadOnlyList<PerformanceMode> BuildPerformanceModesForUi(AppConfig config)
        {
            var configuredModes = config.PerformanceModes?.Count > 0
                ? config.PerformanceModes
                : DefaultConfiguration.Create().PerformanceModes;

            // Clone rather than rebuild field by field: the remembered-effect block added for
            // 5.0.0 (fans, GPU boost, refresh rate, lighting, charge limit) has to reach the UI
            // cards, and a hand-written copy here is exactly where a new field gets dropped.
            return configuredModes
                .Select(mode =>
                {
                    var copy = mode.Clone();
                    if (string.IsNullOrWhiteSpace(copy.Description))
                    {
                        copy.Description = GetDefaultPerformanceModeDescription(mode.Name);
                    }
                    return copy;
                })
                .ToList();
        }

        private static string GetDefaultPerformanceModeDescription(string? modeName)
        {
            return modeName?.Trim().ToLowerInvariant() switch
            {
                "quiet" or "silent" or "powersaver" => "Power saving mode - reduced fan noise, lower power limits. Best for quiet environments and light tasks.",
                "performance" => "High performance mode - higher CPU/GPU power targets for gaming and heavy workloads.",
                "turbo" or "extreme" => "Maximum configured performance profile for short high-load sessions.",
                _ => "Default mode - balanced performance and power consumption. Good for everyday use."
            };
        }
        
        #region GPU Overclocking (NVAPI)
        
        /// <summary>
        /// Initialize GPU overclocking via NVAPI.
        /// </summary>
        private void InitializeGpuOc()
        {
            // First, detect GPU vendor from system info
            DetectGpuVendor();
            
            if (_nvapiService == null)
            {
                GpuOcAvailable = false;
                GpuPowerLimitAvailable = false;
                GpuOcStatus = "NVAPI not available";
                return;
            }
            
            try
            {
                if (_nvapiService.Initialize())
                {
                    GpuNvapiAvailable = true;
                    GpuOcAvailable = _nvapiService.SupportsOverclocking;
                    GpuPowerLimitAvailable = _nvapiService.SupportsPowerLimit;
                    GpuVendor = "NVIDIA";
                    GpuDisplayName = _nvapiService.GpuName;
                    
                    // Preserve driver version from SystemInfo if not already set
                    if (string.IsNullOrEmpty(GpuDriverVersion) || GpuDriverVersion == "Unknown")
                    {
                        var systemInfo = _systemInfoService?.GetSystemInfo();
                        var nvidiaGpu = systemInfo?.Gpus?.FirstOrDefault(g => g.Vendor == "NVIDIA");
                        if (nvidiaGpu != null && !string.IsNullOrEmpty(nvidiaGpu.DriverVersion))
                        {
                            GpuDriverVersion = nvidiaGpu.DriverVersion;
                            _logging.Info($"GPU driver version from SystemInfo: {GpuDriverVersion}");
                        }
                        else
                        {
                            GpuDriverVersion = "Unknown";
                            _logging.Warn("Could not retrieve GPU driver version from SystemInfo");
                        }
                    }
                    
                    // Set limits from the service
                    GpuCoreOffsetMin = _nvapiService.MinCoreOffset;
                    GpuCoreOffsetMax = _nvapiService.MaxCoreOffset;
                    GpuMemoryOffsetMin = _nvapiService.MinMemoryOffset;
                    GpuMemoryOffsetMax = _nvapiService.MaxMemoryOffset;
                    GpuPowerLimitMin = GpuPowerLimitAvailable ? _nvapiService.MinPowerLimit : 100;
                    GpuPowerLimitMax = GpuPowerLimitAvailable ? _nvapiService.MaxPowerLimit : 100;
                    
                    // Get current values
                    GpuCoreClockOffset = _nvapiService.CoreClockOffsetMHz;
                    GpuMemoryClockOffset = _nvapiService.MemoryClockOffsetMHz;
                    GpuPowerLimitPercent = GpuPowerLimitAvailable ? _nvapiService.PowerLimitPercent : 100;
                    GpuVoltageOffsetMv = _nvapiService.VoltageOffsetMv;
                    
                    if (GpuOcAvailable)
                    {
                        GpuOcStatus = GpuPowerLimitAvailable
                            ? $"✓ {_nvapiService.GpuName} - Ready"
                            : $"✓ {_nvapiService.GpuName} - Clock OC ready, power limit locked";
                        _logging.Info($"GPU OC initialized: {_nvapiService.GpuName}, Supports OC: {_nvapiService.SupportsOverclocking}, Supports Power Limit: {_nvapiService.SupportsPowerLimit}");
                    }
                    else if (GpuPowerLimitAvailable)
                    {
                        GpuOcStatus = $"{_nvapiService.GpuName} - Power limit tuning available, clock offsets blocked";
                        _logging.Info($"GPU detected with power-only NVAPI tuning: {_nvapiService.GpuName}");
                    }
                    else
                    {
                        GpuOcStatus = $"{_nvapiService.GpuName} - NVAPI tuning locked by driver/firmware";
                        _logging.Info($"GPU detected but NVAPI tuning writes are locked: {_nvapiService.GpuName}. Power status: {_nvapiService.PowerLimitStatusMessage}");
                    }

                    // Restore saved settings for both full-OC and power-only NVAPI systems.
                    RestoreGpuOcFromConfig();
                }
                else
                {
                    GpuOcAvailable = false;
                    GpuPowerLimitAvailable = false;
                    GpuOcStatus = "NVIDIA GPU not detected";
                    
                    // Try AMD GPU initialization
                    InitializeAmdGpu();
                }
            }
            catch (Exception ex)
            {
                GpuOcAvailable = false;
                GpuPowerLimitAvailable = false;
                GpuOcStatus = $"Initialization failed: {ex.Message}";
                _logging.Error($"GPU OC initialization failed: {ex.Message}", ex);
            }
            
            // Notify UI of limit changes
            OnPropertyChanged(nameof(GpuCoreOffsetMin));
            OnPropertyChanged(nameof(GpuCoreOffsetMax));
            OnPropertyChanged(nameof(GpuMemoryOffsetMin));
            OnPropertyChanged(nameof(GpuMemoryOffsetMax));
            OnPropertyChanged(nameof(GpuPowerLimitMin));
            OnPropertyChanged(nameof(GpuPowerLimitMax));
            NotifyGpuOcMetadataChanged();
        }
        
        /// <summary>
        /// Detect GPU vendor and driver version from SystemInfo.
        /// </summary>
        private void DetectGpuVendor()
        {
            try
            {
                _logging.Info("Detecting GPU vendor from SystemInfo...");
                
                var systemInfo = _systemInfoService?.GetSystemInfo();
                if (systemInfo?.Gpus == null || systemInfo.Gpus.Count == 0)
                {
                    _logging.Warn("No GPUs found in SystemInfo");
                    return;
                }
                
                _logging.Info($"Found {systemInfo.Gpus.Count} GPU(s) in SystemInfo");
                foreach (var gpu in systemInfo.Gpus)
                {
                    _logging.Info($"  → {gpu.Name} (Vendor: {gpu.Vendor}, Driver: {gpu.DriverVersion})");
                }
                
                // Find first discrete GPU (prefer NVIDIA/AMD > Intel > any known vendor > first entry)
                var discreteGpu =
                    systemInfo.Gpus.FirstOrDefault(g => g.Vendor == "NVIDIA" || g.Vendor == "AMD") ??
                    systemInfo.Gpus.FirstOrDefault(g => g.Vendor == "Intel") ??
                    systemInfo.Gpus.FirstOrDefault(g => g.Vendor != "Unknown") ??
                    systemInfo.Gpus[0];
                
                GpuVendor = discreteGpu.Vendor;
                GpuDisplayName = discreteGpu.Name;
                GpuDriverVersion = !string.IsNullOrEmpty(discreteGpu.DriverVersion) 
                    ? discreteGpu.DriverVersion 
                    : "Unknown";
                
                _logging.Info($"Primary GPU selected: {GpuDisplayName} ({GpuVendor}), Driver: {GpuDriverVersion}");
                
                // Notify UI of changes
                OnPropertyChanged(nameof(GpuVendor));
                OnPropertyChanged(nameof(GpuDisplayName));
                OnPropertyChanged(nameof(GpuDriverVersion));
                OnPropertyChanged(nameof(IsNvidiaGpu));
                OnPropertyChanged(nameof(IsAmdGpu));
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to detect GPU vendor: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Initialize AMD GPU (placeholder for future ADLX integration).
        /// </summary>
        private void InitializeAmdGpu()
        {
            _logging.Info($"InitializeAmdGpu called, GpuVendor={GpuVendor}");
            
            if (GpuVendor != "AMD")
            {
                _logging.Info("Not an AMD GPU, skipping AMD initialization");
                return;
            }
            
            // AMD GPU detected — check if ADL service is available
            GpuAmdAvailable = true;
            
            if (_amdGpuService?.IsAvailable == true)
            {
                GpuOcStatus = $"✓ {GpuDisplayName} - AMD overclocking available via ADL2";
                _logging.Info($"AMD GPU OC available: {GpuDisplayName} via ADL2");
            }
            else
            {
                GpuOcStatus = $"⚠ {GpuDisplayName} - Install AMD Adrenalin drivers for GPU tuning";
                _logging.Info($"AMD GPU detected: {GpuDisplayName}. ADL2 not available (Adrenalin drivers required).");
            }
        }
        
        /// <summary>
        /// Apply GPU clock offsets and power limit.
        /// </summary>
        private void ApplyGpuOc()
        {
            if (!ValidateGpuOcPowerSourceForIncrease(showDialogIfBlocked: true))
            {
                return;
            }

            var result = ApplyGpuOcValues(GpuCoreClockOffset, GpuMemoryClockOffset, GpuPowerLimitPercent, GpuVoltageOffsetMv, true, "✓ Applied");
            GpuOcStatus = result.StatusText;
        }

        private bool ValidateGpuOcPowerSourceForIncrease(bool showDialogIfBlocked)
        {
            if (_nvapiService == null)
            {
                return true;
            }

            var isIncrease = GpuOcSafetyGuard.IsIncreaseRequest(
                requestedCore: GpuCoreClockOffset,
                requestedMemory: GpuMemoryClockOffset,
                requestedPowerLimit: GpuPowerLimitPercent,
                requestedVoltage: GpuVoltageOffsetMv,
                currentCore: _nvapiService.CoreClockOffsetMHz,
                currentMemory: _nvapiService.MemoryClockOffsetMHz,
                currentPowerLimit: _nvapiService.PowerLimitPercent,
                currentVoltage: _nvapiService.VoltageOffsetMv);

            if (!isIncrease)
            {
                return true;
            }

            bool isOnAc;
            try
            {
                var powerStatus = System.Windows.Forms.SystemInformation.PowerStatus;
                isOnAc = powerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            }
            catch
            {
                // Best-effort read failed: do not hard-block apply path, but keep a warning trail.
                _logging.Warn("Could not read AC/battery status before GPU OC apply; proceeding.");
                return true;
            }

            if (isOnAc)
            {
                return true;
            }

            if (showDialogIfBlocked)
            {
                System.Windows.MessageBox.Show(
                    "GPU OC increase detected while running on battery power.\n\n" +
                    "Applying higher clocks/power limits on battery can cause unstable clocks, rapid battery drain, and sudden throttling.\n\n" +
                    "Connect AC power before increasing GPU OC settings.",
                    "AC Power Recommended",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }

            GpuOcStatus = "GPU OC increase blocked: connect AC power first";
            _logging.Warn("Blocked GPU OC increase because the system is on battery power.");
            return false;
        }
        
        private void ApplyGpuOcStartupRestore()
        {
            // The interactive Apply/Test Apply paths block an OC increase on battery power
            // (unstable clocks, rapid drain, sudden throttling). Startup restore must honor the
            // same safety gate — a modal dialog during boot would be disruptive, so this skips
            // silently with a logged reason instead of showing the "AC Power Recommended" prompt.
            if (!ValidateGpuOcPowerSourceForIncrease(showDialogIfBlocked: false))
            {
                _logging.Warn("Skipped GPU OC startup restore because the system is on battery power.");
                return;
            }

            var result = ApplyGpuOcValues(GpuCoreClockOffset, GpuMemoryClockOffset, GpuPowerLimitPercent, GpuVoltageOffsetMv, false, "Restored");
            GpuOcStatus = result.StatusText;
        }
        
        /// <summary>
        /// Reset GPU clock offsets and power limit to defaults.
        /// </summary>
        private void ResetGpuOc()
        {
            GpuCoreClockOffset = 0;
            GpuMemoryClockOffset = 0;
            GpuPowerLimitPercent = 100;
            GpuVoltageOffsetMv = 0;
            
            if (_nvapiService != null && GpuNvapiAvailable)
            {
                if (GpuOcAvailable)
                {
                    _nvapiService.SetCoreClockOffset(0);
                    _nvapiService.SetMemoryClockOffset(0);
                    _nvapiService.SetVoltageOffset(0);
                }

                if (GpuPowerLimitAvailable)
                {
                    _nvapiService.SetPowerLimit(100);
                }
            }
            
            GpuOcStatus = GpuOcAvailable
                ? "Reset to defaults (Core: 0 MHz, Memory: 0 MHz, Power: 100%, Voltage: 0 mV)"
                : GpuPowerLimitAvailable
                    ? "Reset to defaults (Power: 100%)"
                    : "Reset to defaults for supported GPU tuning controls";
            SaveGpuOcToConfig(applyOnStartup: false);
            _logging.Info("GPU OC reset to defaults");
        }

        #region AMD GPU Overclocking

        private void ApplyAmdGpuOc()
        {
            if (_amdGpuService == null || !_amdGpuService.IsAvailable)
            {
                _logging.Warn("AMD GPU OC: Service not available");
                return;
            }

            try
            {
                bool coreSuccess = _amdGpuService.SetCoreClockOffset(AmdCoreClockOffset);
                bool memSuccess = _amdGpuService.SetMemoryClockOffset(AmdMemoryClockOffset);
                bool powerSuccess = _amdGpuService.SetPowerLimit(AmdPowerLimitPercent);

                if (coreSuccess && memSuccess && powerSuccess)
                {
                    GpuOcStatus = $"AMD GPU OC Applied: Core {AmdCoreClockOffset:+#;-#;0} MHz, Mem {AmdMemoryClockOffset:+#;-#;0} MHz, Power {AmdPowerLimitPercent}%";
                    _logging.Info($"✓ AMD GPU OC applied: Core={AmdCoreClockOffset}, Mem={AmdMemoryClockOffset}, Power={AmdPowerLimitPercent}%");
                }
                else
                {
                    GpuOcStatus = "AMD GPU OC: Some settings failed to apply";
                    _logging.Warn($"AMD GPU OC partial failure: Core={coreSuccess}, Mem={memSuccess}, Power={powerSuccess}");
                }
            }
            catch (Exception ex)
            {
                GpuOcStatus = $"AMD GPU OC Error: {ex.Message}";
                _logging.Error($"AMD GPU OC failed: {ex.Message}", ex);
            }
        }

        private void ResetAmdGpuOc()
        {
            AmdCoreClockOffset = 0;
            AmdMemoryClockOffset = 0;
            AmdPowerLimitPercent = 0;

            if (_amdGpuService?.IsAvailable == true)
            {
                _amdGpuService.ResetToDefaults();
            }

            GpuOcStatus = "AMD GPU OC reset to defaults";
            _logging.Info("AMD GPU OC reset to defaults");
        }

        #endregion

        private TuningStartupRecoveryOutcome? _pendingHardwareRecovery;

        /// <summary>Which hardware areas a startup recovery has to neutralise.</summary>
        internal static (bool Cpu, bool Gpu) HardwareRecoveryTargets(TuningStartupRecoveryOutcome? outcome) =>
            (outcome?.CpuUndervoltReset ?? false, outcome?.GpuOcReset ?? false);

        private void NeutraliseTuningHardwareAfterRecovery()
        {
            var outcome = _pendingHardwareRecovery;
            _pendingHardwareRecovery = null;
            var (cpu, gpu) = HardwareRecoveryTargets(outcome);

            if (gpu)
            {
                RunStartupTask(() => Task.Run(() =>
                {
                    if (_nvapiService != null && GpuNvapiAvailable)
                    {
                        if (GpuOcAvailable)
                        {
                            _nvapiService.SetCoreClockOffset(0);
                            _nvapiService.SetMemoryClockOffset(0);
                            _nvapiService.SetVoltageOffset(0);
                        }

                        if (GpuPowerLimitAvailable)
                        {
                            _nvapiService.SetPowerLimit(100);
                        }

                        _logging.Warn("Startup recovery: GPU tuning written back to defaults on the hardware (previous session ended during a Test Apply).");
                    }
                    else if (IsAmdGpu && _amdGpuService != null)
                    {
                        _amdGpuService.ResetToDefaults();
                        _logging.Warn("Startup recovery: AMD GPU tuning written back to defaults (previous session ended during a Test Apply).");
                    }
                }), "GPU OC recovery reset");
            }

            if (cpu && IsUndervoltSupported)
            {
                RunStartupTask(
                    () => ReapplySettingWithRetryAsync(
                        "CPU Undervolt recovery reset",
                        async () =>
                        {
                            await _undervoltService.ResetAsync();
                            _logging.Warn("Startup recovery: CPU undervolt written back to defaults on the hardware (previous session ended during a Test Apply).");
                        },
                        maxRetries: 3,
                        initialDelayMs: 3000,
                        maxDelayMs: 8000),
                    "CPU undervolt recovery reset");
            }
        }

        private void RecoverUnconfirmedTuningProfilesAtStartup()
        {
            try
            {
                var config = _configService.Config;
                var outcome = TuningStartupRecoveryCoordinator.Recover(config);

                if (outcome.CpuUndervoltReset)
                {
                    _logging.Warn("Startup safety reset: unconfirmed CPU undervolt test state detected from previous session.");
                }

                if (outcome.GpuOcReset)
                {
                    _logging.Warn("Startup safety reset: unconfirmed GPU OC test state detected from previous session.");
                }

                if (outcome.ConfigChanged)
                {
                    // The reset above only changes saved values. NVAPI offsets and undervolt writes stay
                    // live in the driver / CPU after the process that applied them is gone, so a Test
                    // Apply cut short by a crash would otherwise keep running untested settings until a
                    // reboot while the UI claimed a safe reset. Hardware is zeroed once init has finished.
                    _pendingHardwareRecovery = outcome;

                    _configService.Save(config);

                    StartupRecoveryNoticeVisible = true;
                    StartupRecoveryNoticeText = BuildStartupRecoveryNoticeText(outcome);
                }
                else
                {
                    StartupRecoveryNoticeVisible = false;
                    StartupRecoveryNoticeText = string.Empty;
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"Startup tuning safety recovery check failed: {ex.Message}");
            }
        }

        private static string BuildStartupRecoveryNoticeText(TuningStartupRecoveryOutcome outcome)
        {
            if (outcome.CpuUndervoltReset && outcome.GpuOcReset)
            {
                return "Startup safety reset applied: an unconfirmed CPU undervolt test and GPU OC test were detected from the previous session. Tuning has been reset to safe defaults.";
            }

            if (outcome.CpuUndervoltReset)
            {
                return "Startup safety reset applied: an unconfirmed CPU undervolt test was detected from the previous session. CPU undervolt has been reset to safe defaults.";
            }

            if (outcome.GpuOcReset)
            {
                return "Startup safety reset applied: an unconfirmed GPU OC test was detected from the previous session. GPU tuning has been reset to safe defaults.";
            }

            return string.Empty;
        }

        private void SetUndervoltTestPendingFlag(bool pending)
        {
            try
            {
                var config = _configService.Config;
                config.Undervolt ??= new UndervoltPreferences();
                config.Undervolt.PendingTestApply = pending;
                config.Undervolt.StartupPendingConfirmation = pending;
                if (!pending)
                {
                    config.Undervolt.LastStartupHadUnconfirmedState = false;
                }
                _configService.Save(config);
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to persist undervolt pending-test metadata: {ex.Message}");
            }
        }

        private void SetGpuOcTestPendingFlag(bool pending)
        {
            try
            {
                var config = _configService.Config;
                config.GpuOc ??= new GpuOcSettings();
                config.GpuOc.PendingTestApply = pending;
                config.GpuOc.StartupPendingConfirmation = pending;
                if (!pending)
                {
                    config.GpuOc.LastStartupHadUnconfirmedState = false;
                }
                _configService.Save(config);
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to persist GPU OC pending-test metadata: {ex.Message}");
            }
        }

        private void RecordConfirmedGpuOcMetadata()
        {
            try
            {
                var config = _configService.Config;
                config.GpuOc ??= new GpuOcSettings();
                config.GpuOc.LastConfirmedCoreClockOffsetMHz = GpuOcAvailable ? GpuCoreClockOffset : 0;
                config.GpuOc.LastConfirmedMemoryClockOffsetMHz = GpuOcAvailable ? GpuMemoryClockOffset : 0;
                config.GpuOc.LastConfirmedPowerLimitPercent = GpuPowerLimitPercent;
                config.GpuOc.LastConfirmedVoltageOffsetMv = GpuOcAvailable ? GpuVoltageOffsetMv : 0;
                config.GpuOc.LastConfirmedAtUtc = DateTime.UtcNow;
                config.GpuOc.PendingTestApply = false;
                config.GpuOc.StartupPendingConfirmation = false;
                config.GpuOc.LastStartupHadUnconfirmedState = false;
                _configService.Save(config);
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to persist GPU OC confirmed-profile metadata: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Save GPU OC settings to config for persistence.
        /// </summary>
        private void SaveGpuOcToConfig(bool applyOnStartup)
        {
            try
            {
                var config = _configService.Config;
                if (config.GpuOc == null)
                    config.GpuOc = new GpuOcSettings();
                
                config.GpuOc.CoreClockOffsetMHz = GpuOcAvailable ? GpuCoreClockOffset : 0;
                config.GpuOc.MemoryClockOffsetMHz = GpuOcAvailable ? GpuMemoryClockOffset : 0;
                config.GpuOc.PowerLimitPercent = GpuPowerLimitPercent;
                config.GpuOc.VoltageOffsetMv = GpuOcAvailable ? GpuVoltageOffsetMv : 0;
                config.GpuOc.ApplyOnStartup = applyOnStartup;

                _configService.Save(config);
                OnPropertyChanged(nameof(GpuOcStartupReapplyChipText));
                OnPropertyChanged(nameof(GpuOcStartupReapplyChipBrush));
                _logging.Info($"GPU OC settings saved: Core={GpuCoreClockOffset}, Mem={GpuMemoryClockOffset}, Power={GpuPowerLimitPercent}%, Voltage={GpuVoltageOffsetMv}mV, StartupReapply={applyOnStartup}");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save GPU OC settings: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Restore GPU OC settings from config on startup.
        /// </summary>
        private void RestoreGpuOcFromConfig()
        {
            try
            {
                var config = _configService.Config;
                if (config.GpuOc != null && config.GpuOc.ApplyOnStartup)
                {
                    if (!ShouldRunStartupHardwareRestore(StartupRestoreCategory.Tuning))
                    {
                        _logging.Warn("Startup tuning restore is disabled - skipping automatic GPU OC reapply");
                        return;
                    }

                    // Confirmation via Test Apply -> Keep is permanent, so without this an overclock
                    // proved stable once reapplies on every boot forever - including the boot right
                    // after it took the machine down. The value is kept and the offsets stay in the
                    // config; what is withdrawn is the authorization to apply them with nobody
                    // watching, which the user restores by confirming again.
                    if (!StartupRestorePolicy.MayReapplyTuning(_lastShutdownState))
                    {
                        _logging.Warn("Last session ended in a crash - not reapplying the GPU OC automatically. " +
                                      "The saved offsets are unchanged; use Test Apply, then Keep, to re-confirm.");
                        GpuOcStatus = "Startup reapply held back - the last session ended in a crash. " +
                                      "Use Test Apply, then Keep, to re-confirm.";
                        return;
                    }

                    var guardrailNote = ApplyGpuOcRequestToUi(
                        config.GpuOc.CoreClockOffsetMHz,
                        config.GpuOc.MemoryClockOffsetMHz,
                        config.GpuOc.PowerLimitPercent,
                        config.GpuOc.VoltageOffsetMv ?? 0);
                    
                    _logging.Info($"GPU OC settings restored from config: Core={GpuCoreClockOffset}, Mem={GpuMemoryClockOffset}, Power={GpuPowerLimitPercent}%, Voltage={GpuVoltageOffsetMv}mV");
                    if (!string.IsNullOrEmpty(guardrailNote))
                    {
                        GpuOcStatus = $"Restored with guardrails: {guardrailNote}";
                        _logging.Info($"GPU OC restore adjusted to detected limits: {guardrailNote}");
                    }
                    
                    // Apply restored settings after a short delay
                    RunStartupTask(async () =>
                    {
                        await Task.Delay(2000); // Wait for GPU to be fully ready
                        var dispatcher = App.Current?.Dispatcher;
                        if (dispatcher != null)
                        {
                            await dispatcher.InvokeAsync(ApplyGpuOcStartupRestore);
                        }
                        else
                        {
                            ApplyGpuOcStartupRestore();
                        }
                    }, "GPU OC restore");
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to restore GPU OC settings: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Load saved GPU OC profiles from config.
        /// </summary>
        private void LoadGpuOcProfiles()
        {
            try
            {
                GpuOcProfiles.Clear();

                foreach (var builtInProfile in BuildBuiltInGpuOcProfiles())
                {
                    GpuOcProfiles.Add(builtInProfile);
                }
                
                // Load custom profiles from config
                var config = _configService.Config;
                foreach (var profile in config.GpuOcProfiles)
                {
                    if (!GpuOcProfiles.Any(p => p.Name == profile.Name))
                    {
                        GpuOcProfiles.Add(profile);
                    }
                }

                var lastProfileName = config.LastGpuOcProfileName switch
                {
                    "Power Saver" => "Safe",
                    "Mild OC" => "Balanced",
                    _ => config.LastGpuOcProfileName
                };

                SelectedGpuOcProfile = GpuOcProfiles.FirstOrDefault(p => p.Name == lastProfileName) ?? GpuOcProfiles.FirstOrDefault();
                
                _logging.Info($"Loaded {GpuOcProfiles.Count} GPU OC profiles ({config.GpuOcProfiles.Count} custom)");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to load GPU OC profiles: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Load a GPU OC profile into the sliders.
        /// </summary>
        private void LoadGpuOcProfile(Models.GpuOcProfile profile)
        {
            var guardrailNote = ApplyGpuOcRequestToUi(
                profile.CoreClockOffsetMHz,
                profile.MemoryClockOffsetMHz,
                profile.PowerLimitPercent,
                profile.VoltageOffsetMv);
            
            _logging.Info($"Loaded GPU OC profile: {profile.Name} (Core: {profile.CoreClockOffsetMHz}, Mem: {profile.MemoryClockOffsetMHz}, Power: {profile.PowerLimitPercent}%, Voltage: {profile.VoltageOffsetMv}mV)");
            GpuOcStatus = string.IsNullOrEmpty(guardrailNote)
                ? $"Loaded profile: {profile.Name}"
                : $"Loaded '{profile.Name}' with guardrails: {guardrailNote}";
            
            // Save last selected profile
            var config = _configService.Config;
            config.LastGpuOcProfileName = profile.Name;
            _configService.Save(config);
        }
        
        /// <summary>
        /// Save current GPU OC settings as a new profile.
        /// </summary>
        private void SaveGpuOcProfile()
        {
            if (string.IsNullOrWhiteSpace(NewGpuOcProfileName))
            {
                System.Windows.MessageBox.Show("Please enter a name for the profile.", "Profile Name Required",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
            
            // Check if name already exists (for built-in profiles)
            if (GpuOcProfiles.Any(p => p.Name == NewGpuOcProfileName && 
                IsBuiltInGpuOcProfile(p.Name)))
            {
                System.Windows.MessageBox.Show("Cannot overwrite built-in profiles. Please choose a different name.",
                    "Invalid Name", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
            
            // Remove existing profile with same name
            var existing = GpuOcProfiles.FirstOrDefault(p => p.Name == NewGpuOcProfileName);
            if (existing != null)
            {
                GpuOcProfiles.Remove(existing);
            }
            
            // Create new profile
            var profile = new Models.GpuOcProfile
            {
                Name = NewGpuOcProfileName,
                CoreClockOffsetMHz = GpuCoreClockOffset,
                MemoryClockOffsetMHz = GpuMemoryClockOffset,
                PowerLimitPercent = GpuPowerLimitPercent,
                VoltageOffsetMv = GpuVoltageOffsetMv,
                Description = $"Custom profile: Core {GpuCoreClockOffsetText}, Mem {GpuMemoryClockOffsetText}, Power {GpuPowerLimitText}, Voltage {GpuVoltageOffsetText}",
                CreatedAt = DateTime.Now,
                ModifiedAt = DateTime.Now
            };
            
            GpuOcProfiles.Add(profile);
            SelectedGpuOcProfile = profile;
            
            // Save to config
            SaveGpuOcProfilesToConfig();
            
            // Clear input
            NewGpuOcProfileName = "";
            
            GpuOcStatus = $"✓ Saved profile: {profile.Name}";
            _logging.Info($"Saved GPU OC profile: {profile.Name}");
        }
        
        /// <summary>
        /// Delete the selected GPU OC profile.
        /// </summary>
        private void DeleteGpuOcProfile()
        {
            if (SelectedGpuOcProfile == null)
                return;
            
            // Don't allow deleting built-in profiles
            if (IsBuiltInGpuOcProfile(SelectedGpuOcProfile.Name))
            {
                System.Windows.MessageBox.Show("Cannot delete built-in profiles.", "Delete Profile",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
            
            var profileName = SelectedGpuOcProfile.Name;
            GpuOcProfiles.Remove(SelectedGpuOcProfile);
            SelectedGpuOcProfile = GpuOcProfiles.FirstOrDefault();
            
            // Save to config
            SaveGpuOcProfilesToConfig();
            
            GpuOcStatus = $"Deleted profile: {profileName}";
            _logging.Info($"Deleted GPU OC profile: {profileName}");
        }
        
        /// <summary>
        /// Save custom GPU OC profiles to config.
        /// </summary>
        private void SaveGpuOcProfilesToConfig()
        {
            try
            {
                var config = _configService.Config;
                
                // Only save custom profiles (not built-in)
                config.GpuOcProfiles = GpuOcProfiles
                    .Where(p => !IsBuiltInGpuOcProfile(p.Name))
                    .ToList();
                
                _configService.Save(config);
                _logging.Info($"Saved {config.GpuOcProfiles.Count} custom GPU OC profiles to config");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save GPU OC profiles: {ex.Message}");
            }
        }
        
        #endregion
        
        /// <summary>
        /// Reapply saved performance mode on startup.
        /// Throws an exception if the operation fails, enabling retry logic.
        /// </summary>
        private void ReapplySavedPerformanceMode(PerformanceMode mode)
        {
            _logging.Info($"Reapplying saved performance mode on startup: {mode.Name}");
            
            try
            {
                // Apply the performance mode via the service
                _performanceModeService.Apply(mode);
                
                _logging.Info($"✓ Performance mode reapplied on startup: {mode.Name}");
                
                // Update UI on dispatcher thread
                App.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    OnPropertyChanged(nameof(CurrentPerformanceModeName));
                    OnPropertyChanged(nameof(SelectedPerformanceMode));
                });
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to reapply performance mode: {ex.Message}");
                throw; // Re-throw to trigger retry logic
            }
        }
        
        private void ApplyPerformanceMode()
        {
            if (SelectedPerformanceMode != null)
            {
                _performanceModeService.Apply(SelectedPerformanceMode);
                ClearSavedModeNotAppliedAtStartup();
                _logging.Info($"Performance mode applied: {SelectedPerformanceMode.Name}");
                
                // Save the selected mode to config for persistence
                var config = _configService.Config;
                config.LastPerformanceModeName = SelectedPerformanceMode.Name;
                _configService.Save(config);
                _logging.Info($"Performance mode saved to config: {SelectedPerformanceMode.Name}");
                
                OnPropertyChanged(nameof(CurrentPerformanceModeName));
                OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
                OnPropertyChanged(nameof(SelectedPerformanceMode));
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
                OnPropertyChanged(nameof(IsFanPerformanceLinked));
                OnPropertyChanged(nameof(FanPerformanceLinkBadgeText));
                OnPropertyChanged(nameof(PerformanceModeFanPolicyHint));
                OnPropertyChanged(nameof(ShowFanPerformanceInfoBanner));
            }
        }

        public void RefreshFanLinkState()
        {
            OnPropertyChanged(nameof(IsFanPerformanceLinked));
            OnPropertyChanged(nameof(FanPerformanceLinkBadgeText));
            OnPropertyChanged(nameof(PerformanceModeFanPolicyHint));
            OnPropertyChanged(nameof(ShowFanPerformanceInfoBanner));
        }

        private void DismissFanPerformanceInfoBanner()
        {
            var config = _configService.Config;
            if (config.DismissedFanPerformanceDecouplingNotice)
            {
                return;
            }

            config.DismissedFanPerformanceDecouplingNotice = true;
            _configService.Save(config);
            RefreshFanLinkState();
        }
        
        public string CurrentPerformanceModeName => ResolveCurrentPerformanceModeName(
            SelectedPerformanceMode?.Name, _savedModeNotAppliedAtStartup);

        /// <summary>
        /// Status label for the active performance mode. A mode that was only pre-selected from
        /// config (startup restore disabled, nothing applied yet) is reported as firmware
        /// "Default", matching the runtime-confirmed labels elsewhere (GitHub #199).
        /// </summary>
        internal static string ResolveCurrentPerformanceModeName(string? selectedModeName, bool savedModeNotAppliedAtStartup)
        {
            if (savedModeNotAppliedAtStartup)
            {
                return "Default";
            }

            return selectedModeName ?? "Auto";
        }

        private void MarkSavedModeNotAppliedAtStartup()
        {
            _savedModeNotAppliedAtStartup = true;
            OnPropertyChanged(nameof(CurrentPerformanceModeName));
            OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
        }

        private void ClearSavedModeNotAppliedAtStartup()
        {
            if (!_savedModeNotAppliedAtStartup)
            {
                return;
            }

            _savedModeNotAppliedAtStartup = false;
            OnPropertyChanged(nameof(CurrentPerformanceModeName));
            OnPropertyChanged(nameof(CurrentPerformanceModeIndicator));
        }

        public string CurrentPerformanceModeIndicator
        {
            get
            {
                var modeName = CurrentPerformanceModeName;

                if (!IsPerformanceMode)
                {
                    return modeName;
                }

                if (!GpuPowerBoostAvailable)
                {
                    return $"{modeName} • GPU Power: base";
                }

                var boostText = GpuPowerBoostLevel switch
                {
                    "Maximum" => "+15W GPU Boost",
                    "Extended" => "+25W GPU Boost",
                    "Medium" => "Balanced GPU power",
                    "Minimum" => "Base TGP",
                    _ => "GPU power unknown"
                };

                return $"{modeName} • {boostText}";
            }
        }
        
        // Mode boolean properties for UI binding
        public bool IsQuietMode => SelectedPerformanceMode?.Name == "Quiet";
        public bool IsBalancedMode => SelectedPerformanceMode?.Name == "Balanced";
        public bool IsPerformanceMode => SelectedPerformanceMode?.Name == "Performance";
        
        // Command for selecting performance mode from Advanced view
        public ICommand SelectPerformanceModeCommand { get; }

        /// <summary>Stores the machine's current fans / GPU boost / refresh rate / lighting / charge limit in the selected mode.</summary>
        public ICommand RememberCurrentStateToModeCommand { get; }

        /// <summary>What the selected mode will change beyond its power limits (5.0.0, WP-43).</summary>
        public string SelectedPerformanceModeEffectsSummary =>
            SelectedPerformanceMode?.RememberedEffectsSummary ?? "Nothing yet - power limits only";

        private string _modeMemoryStatusText = string.Empty;

        /// <summary>Result of the last "remember current state" action, empty when there is nothing to say.</summary>
        public string ModeMemoryStatusText
        {
            get => _modeMemoryStatusText;
            private set
            {
                if (_modeMemoryStatusText != value)
                {
                    _modeMemoryStatusText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasModeMemoryStatus));
                }
            }
        }

        public bool HasModeMemoryStatus => !string.IsNullOrEmpty(_modeMemoryStatusText);

        /// <summary>
        /// Captures the current hardware state into the selected mode and persists it. Only the
        /// mode's remembered-effect block changes - power limits, name and description are untouched.
        /// </summary>
        private void RememberCurrentStateToMode()
        {
            var selected = SelectedPerformanceMode;
            if (selected == null)
            {
                return;
            }

            var snapshot = _performanceModeService.CaptureCurrentState();
            if (snapshot == null)
            {
                ModeMemoryStatusText = "Could not read the current settings on this machine.";
                return;
            }

            var config = _configService.Config;
            var stored = config.PerformanceModes?.FirstOrDefault(m =>
                m.Name.Equals(selected.Name, StringComparison.OrdinalIgnoreCase));

            if (stored == null)
            {
                ModeMemoryStatusText = $"'{selected.Name}' is not a saved mode, so there is nowhere to store this.";
                return;
            }

            snapshot.ApplyTo(stored);
            _configService.Save(config);

            // Update the card in place so the summary reflects the capture without a restart.
            selected.CopyRememberedEffectsFrom(stored);
            OnPropertyChanged(nameof(SelectedPerformanceModeEffectsSummary));

            ModeMemoryStatusText = selected.HasRememberedEffects
                ? $"'{selected.Name}' now remembers: {selected.RememberedEffectsSummary}"
                : $"'{selected.Name}' has nothing to remember - the fan state could not be read.";

            _logging.Info($"Performance mode '{selected.Name}' remembered current state: {selected.RememberedEffectsSummary}");
        }
        
        private void SelectPerformanceMode(string modeName)
        {
            var mode = PerformanceModes.FirstOrDefault(m => m.Name == modeName);
            if (mode != null)
            {
                SelectedPerformanceMode = mode;
                ApplyPerformanceMode();
            }
        }
        
        /// <summary>
        /// Select a performance mode by name without applying it.
        /// Used for UI synchronization when mode is changed externally and the change should
        /// NOT become the persisted startup preference (e.g. automatic power-source switching,
        /// or a temporary safety rollback). For a deliberate user action that already applied
        /// the mode through a different entry point (tray menu, hotkey, General quick-profile
        /// buttons), use <see cref="SelectModeByNameNoApplyAndSave"/> instead so the choice
        /// survives a relaunch.
        /// </summary>
        public void SelectModeByNameNoApply(string modeName)
        {
            var mode = PerformanceModes.FirstOrDefault(m =>
                m.Name.Equals(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null)
            {
                // Called when a mode was applied elsewhere (tray, hotkey, automation) - even if
                // it matches the pre-selected saved mode, it is now genuinely active.
                ClearSavedModeNotAppliedAtStartup();
            }
            if (mode != null && _selectedPerformanceMode != mode)
            {
                _selectedPerformanceMode = mode;
                OnPropertyChanged(nameof(SelectedPerformanceMode));
                OnPropertyChanged(nameof(CurrentPerformanceModeName));
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
            }
        }

        /// <summary>
        /// Select a performance mode by name without re-applying it to hardware, and persist it
        /// as the startup preference. Use this when another entry point (tray menu, hotkey quick
        /// profile, General page quick-profile buttons) already applied the mode directly through
        /// <see cref="PerformanceModeService"/> and only needs this view-model's selection and
        /// config persistence kept in sync — otherwise the choice silently reverts to the last
        /// value saved via this page's own controls on next launch (GitHub #145).
        /// </summary>
        public void SelectModeByNameNoApplyAndSave(string modeName)
        {
            SelectModeByNameNoApply(modeName);
            var mode = PerformanceModes.FirstOrDefault(m =>
                m.Name.Equals(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null)
            {
                SavePerformanceModeToConfig(mode.Name);
            }
        }

        /// <summary>
        /// Select and apply a performance mode but don't save to config.
        /// Used when restoring defaults after game exit - we apply balanced mode 
        /// temporarily but preserve the user's saved preference for next startup.
        /// </summary>
        public void SelectPerformanceModeWithoutSave(string modeName)
        {
            var mode = PerformanceModes.FirstOrDefault(m => 
                m.Name.Equals(modeName, StringComparison.OrdinalIgnoreCase));
            if (mode != null)
            {
                _selectedPerformanceMode = mode;
                _performanceModeService.Apply(mode);
                ClearSavedModeNotAppliedAtStartup();
                _logging.Info($"Performance mode applied (temporary, not saved): {mode.Name}");
                
                OnPropertyChanged(nameof(SelectedPerformanceMode));
                OnPropertyChanged(nameof(CurrentPerformanceModeName));
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
            }
        }

        private async Task ApplyUndervoltAsync()
        {
            try
            {
                UndervoltLastActionText = "Applying CPU tuning settings...";
                UndervoltLastActionColor = System.Windows.Media.Brushes.SkyBlue;
                await ExecuteWithLoadingAsync(async () =>
                {
                    var offset = new UndervoltOffset
                    {
                        CoreMv = RequestedCoreOffset,
                        CacheMv = RequestedCacheOffset
                    };

                    // Add per-core offsets if enabled
                    if (EnablePerCoreUndervolt && RequestedPerCoreOffsets != null)
                    {
                        offset.PerCoreOffsetsMv = RequestedPerCoreOffsets;
                    }

                    _undervoltApplyAttempted = true;
                    await _undervoltService.ApplyAsync(offset);

                    // Save undervolt preferences to config, preserving the existing ApplyOnStartup flag.
                    // Direct Apply saves the current values but does not enable startup reapply.
                    // Startup reapply is only granted after the Test Apply -> Keep flow completes.
                    var config = _configService.Config;
                    config.Undervolt ??= new UndervoltPreferences();
                    config.Undervolt.DefaultOffset ??= new UndervoltOffset();
                    config.Undervolt.DefaultOffset.CoreMv = RequestedCoreOffset;
                    config.Undervolt.DefaultOffset.CacheMv = RequestedCacheOffset;
                    config.Undervolt.EnablePerCoreUndervolt = EnablePerCoreUndervolt;
                    config.Undervolt.PerCoreOffsetsMv = RequestedPerCoreOffsets?.Clone() as int?[];
                    config.Undervolt.RespectExternalControllers = RespectExternalUndervolt;
                    // Do not modify ApplyOnStartup here — preserve the previously confirmed state.
                    _configService.Save(config);
                }, "Applying undervolt settings...");

                UndervoltLastActionText = IsAmdCpu
                    ? $"Curve Optimizer applied: Core {RequestedCoreOffset:+0;-0;0} mV eq., iGPU {RequestedCacheOffset:+0;-0;0} mV eq."
                    : $"Undervolt applied: Core {RequestedCoreOffset:+0;-0;0} mV, Cache {RequestedCacheOffset:+0;-0;0} mV";
                UndervoltLastActionColor = System.Windows.Media.Brushes.Lime;
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SystemControlViewModel",
                    operation: "ApplyUndervoltAsync",
                    message: "Failed to apply undervolt",
                    ex: ex);
                UndervoltLastActionText = $"Apply failed: {ex.Message}";
                UndervoltLastActionColor = System.Windows.Media.Brushes.OrangeRed;
                System.Windows.MessageBox.Show(
                    $"Failed to apply undervolt settings:\n\n{ex.Message}\n\n" +
                    "This may be caused by:\n" +
                    "• MSR access blocked (install PawnIO or disable Secure Boot)\n" +
                    "• HVCI/Core Isolation enabled\n" +
                    "• Unsupported CPU",
                    "Undervolt Failed",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        }

        private async Task ResetUndervoltAsync()
        {
            try
            {
                UndervoltLastActionText = IsAmdCpu ? "Resetting Curve Optimizer offsets..." : "Resetting undervolt offsets...";
                UndervoltLastActionColor = System.Windows.Media.Brushes.SkyBlue;
                await _undervoltService.ResetAsync();
                UndervoltLastActionText = IsAmdCpu ? "Curve Optimizer offsets reset to defaults" : "Undervolt offsets reset to defaults";
                UndervoltLastActionColor = System.Windows.Media.Brushes.Lime;
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SystemControlViewModel",
                    operation: "ResetUndervoltAsync",
                    message: "Failed to reset undervolt",
                    ex: ex);
                UndervoltLastActionText = $"Reset failed: {ex.Message}";
                UndervoltLastActionColor = System.Windows.Media.Brushes.OrangeRed;
            }
        }

        private async Task ApplyUndervoltPresetAsync(object? parameter)
        {
            if (parameter is string offsetStr && double.TryParse(offsetStr, out double offset))
            {
                RequestedCoreOffset = offset;
                RequestedCacheOffset = offset;
                await ApplyUndervoltAsync();
            }
        }
        
        /// <summary>
        /// Apply aggressive undervolt (-140mV) with confirmation dialog.
        /// High undervolt values can cause system instability, BSODs, or crashes.
        /// </summary>
        private async Task ApplyAggressiveUndervoltAsync()
        {
            var result = System.Windows.MessageBox.Show(
                "⚠️ WARNING: Aggressive Undervolt\n\n" +
                "You are about to apply a -140mV undervolt offset.\n\n" +
                "This is an aggressive setting that may cause:\n" +
                "• Blue screen crashes (BSOD)\n" +
                "• Application crashes or freezes\n" +
                "• System instability under load\n\n" +
                "Only proceed if you understand the risks and are prepared to:\n" +
                "• Reboot if your system becomes unstable\n" +
                "• Test thoroughly with stress tests (Prime95, OCCT)\n\n" +
                "The undervolt will not persist after reboot, so a crash will reset it.\n\n" +
                "Continue with -140mV undervolt?",
                "Aggressive Undervolt Warning",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);
            
            if (result == System.Windows.MessageBoxResult.Yes)
            {
                _logging.Warn("User confirmed aggressive undervolt (-140mV)");
                RequestedCoreOffset = -140;
                RequestedCacheOffset = -140;
                await ApplyUndervoltAsync();
            }
            else
            {
                _logging.Info("User cancelled aggressive undervolt");
            }
        }

        #region EDP Throttling Mitigation

        private void OnEdpThrottlingDetected(object? sender, EdpThrottlingEventArgs e)
        {
            _logging.Info($"EDP throttling detected at {e.Timestamp:O}");
        }

        private void OnEdpMitigationApplied(object? sender, EdpThrottlingEventArgs e)
        {
            _logging.Info($"EDP throttling mitigation applied: {e.UndervoltOffsetMv}mV additional undervolt");
        }

        private void OnEdpMitigationRemoved(object? sender, EdpThrottlingEventArgs e)
        {
            _logging.Info($"EDP throttling mitigation removed");
        }

        #endregion

        #region AMD Power/Temperature Controls

        private void ApplyAmdPowerLimits()
        {
            if (_undervoltService?.Provider is not AmdUndervoltProvider amdProvider)
            {
                _logging.Warn("AMD power limits not available - not an AMD CPU or provider not initialized");
                return;
            }

            try
            {
                // All four limits, not just STAPM.
                //
                // Sending only the stapm-limit message does nothing on Strix Point: measured
                // 2026-08-22 on board 8D87, MP1 0x14 returns Ok and moves no slot in the SMU's
                // own power table, because STAPM there mirrors the fast limit rather than being
                // independently settable. And even where it does land, the ceiling passes to the
                // next limit down - so raising three of four leaves PPT APU binding. This button
                // used to write one inert message and report success.
                uint mw = AmdStapmLimitWatts * 1000;
                var report = amdProvider.ApplyPowerLimits(new RyzenPowerLimits
                {
                    StapmLimit = mw,
                    FastLimit = mw,
                    SlowLimit = mw,
                    ApuSlowLimit = mw
                });

                var tempResult = amdProvider.SetTctlTemp(AmdTempLimitC);

                // The Tctl write is refused on some Ryzen parts (7840HS, #226) while the power limits land;
                // saving only when both succeeded meant nothing was ever persisted or restored there.
                if (report.AnyAccepted)
                {
                    _logging.Info($"AMD power limits applied: {AmdStapmLimitWatts}W to all four " +
                                  $"({report}), Temp={AmdTempLimitC}°C ({tempResult})");
                    SaveAmdPowerLimitsToConfig();
                }
                else
                {
                    // Nothing was accepted here, so "partially applied" was wrong (#298).
                    _logging.Warn($"AMD power limits not applied: the SMU accepted none of the limit writes " +
                                  $"(limits={report}, Temp={tempResult}). Nothing was saved.");
                }

                // Verify by outcome. A status code cannot tell an accepted write from an effective
                // one - that is the whole reason the readback exists - so ask the silicon.
                RefreshAmdPowerLimitReadback();
                if (AmdLimitReadbackDiffersFromRequest)
                {
                    _logging.Warn($"AMD power limits: requested {AmdStapmLimitWatts} W but the SMU " +
                                  $"reads back {_amdLimitReadback?.StapmWatts:F1} W.");
                }
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to apply AMD power limits: {ex.Message}", ex);
            }
        }

        private void ResetAmdPowerLimits()
        {
            // #285: this used to write 25 W to all four limits and save it, so every later launch
            // reapplied 25 W - well under the stock limit of a 45 W H-series part. OmenCore can't
            // read the stock limits back, so reset forgets the saved limits instead; the firmware's
            // own limits apply again after a restart.
            AmdStapmLimitWatts = 25;
            AmdTempLimitC = 95;
            try
            {
                var config = _configService.Config;
                config.AmdPowerLimits = null;
                _configService.Save(config);
                _logging.Info("AMD power limits cleared: nothing is reapplied at startup; the firmware's own limits return after a restart");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to clear saved AMD power limits: {ex.Message}");
            }
        }

        private void SaveAmdPowerLimitsToConfig()
        {
            try
            {
                var config = _configService.Config;
                if (config.AmdPowerLimits == null)
                    config.AmdPowerLimits = new AmdPowerLimits();
                
                config.AmdPowerLimits.StapmLimitWatts = AmdStapmLimitWatts;
                config.AmdPowerLimits.TempLimitC = AmdTempLimitC;
                
                _configService.Save(config);
                _logging.Info($"AMD power limits saved: STAPM={AmdStapmLimitWatts}W, Temp={AmdTempLimitC}°C");
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to save AMD power limits: {ex.Message}");
            }
        }

        private void RestoreAmdPowerLimitsFromConfig()
        {
            try
            {
                var config = _configService.Config;
                if (config.AmdPowerLimits != null)
                {
                    AmdStapmLimitWatts = config.AmdPowerLimits.StapmLimitWatts;
                    AmdTempLimitC = config.AmdPowerLimits.TempLimitC;
                    
                    _logging.Info($"AMD power limits restored: STAPM={AmdStapmLimitWatts}W, Temp={AmdTempLimitC}°C");

                    // #285: this ran even with startup tuning restore off, like the undervolt and
                    // TCC restores it sits beside are gated on.
                    if (!ShouldRunStartupHardwareRestore(StartupRestoreCategory.Tuning))
                    {
                        _logging.Warn("Startup tuning restore is disabled - skipping automatic AMD power limit reapply");
                        return;
                    }
                    
                    // Apply after delay
                    RunStartupTask(async () =>
                    {
                        await Task.Delay(2000);
                        var dispatcher = System.Windows.Application.Current?.Dispatcher;
                        if (dispatcher != null)
                        {
                            await dispatcher.InvokeAsync(ApplyAmdPowerLimits);
                        }
                        else
                        {
                            ApplyAmdPowerLimits();
                        }
                    }, "AMD power limits restore");
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to restore AMD power limits: {ex.Message}");
            }
        }

        #endregion

        public void Cleanup()
        {
            if (_hardwareMonitoringService != null)
                _hardwareMonitoringService.SampleUpdated -= OnMonitoringSampleUpdated;
            if (_edpMitigationService != null)
            {
                _edpMitigationService.ThrottlingDetected -= OnEdpThrottlingDetected;
                _edpMitigationService.MitigationApplied -= OnEdpMitigationApplied;
                _edpMitigationService.MitigationRemoved -= OnEdpMitigationRemoved;
            }
        }

public class PerCoreOffsetViewModel : ViewModelBase
        {
            private int? _offsetMv;

            public string CoreName { get; set; } = string.Empty;
            public int CoreIndex { get; set; }

            public int? OffsetMv
            {
                get => _offsetMv;
                set
                {
                    if (_offsetMv != value)
                    {
                        _offsetMv = value;
                        OnPropertyChanged();
                        OnPropertyChanged(nameof(OffsetText));
                    }
                }
            }

            public string OffsetText => OffsetMv.HasValue ? $"{OffsetMv.Value:+0;-0;0} mV" : "Global";
        }
    }
}
