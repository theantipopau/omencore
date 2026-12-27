using System;
using OmenCore.Localization;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OmenCore.Models;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;
using OmenCore.Utils;

namespace OmenCore.ViewModels
{
    public class SettingsViewModel : ViewModelBase, IDisposable
    {
        private readonly LoggingService _logging;
        private readonly ConfigurationService _configService;
        private readonly AppConfig _config;
        private readonly SystemInfoService _systemInfoService;
        private readonly FanCleaningService _fanCleaningService;
        private readonly BiosUpdateService _biosUpdateService;
        private readonly OmenKeyService? _omenKeyService;
        private readonly OsdService? _osdService;
        private readonly HardwareMonitoringService? _hardwareMonitoringService;
        private readonly RuntimePollingCoordinator? _pollingCoordinator;
        private readonly Hardware.HpWmiBios? _wmiBios;
        private readonly PowerAutomationService? _powerAutomationService;
        private readonly ProfileExportService _profileExportService;
        private readonly DiagnosticExportService _diagnosticsExportService;
        private readonly ResumeRecoveryDiagnosticsService? _resumeRecoveryDiagnostics;
        private readonly Hardware.DeviceCapabilities? _detectedCapabilities;
        
        private bool _startWithWindows;
        private bool _startMinimized;
        private bool _minimizeToTrayOnClose = true;
        private bool _stayOnTop;
        private bool _headlessMode;
        private bool _liteModeEnabled;
        private bool _linkFanToPerformanceMode;
        private bool _enableStartupHardwareRestore;
        private bool _startupRestoreFansEnabled;
        private bool _restoreMaxFanOnStartup;
        private bool _startupRestorePerformanceEnabled;
        private bool _startupRestoreRgbEnabled;
        private bool _startupRestoreTuningEnabled;
        private bool _allowStartupRestoreOnOmen16OrVictus;
        private bool _useSoftwareRendering;
        private bool _reduceMotion;
        private string _language = OmenCore.Localization.Language.SystemDefault;
        private int _uiScalePercent = OmenCore.Utils.UiScale.Default;
        private int _historyCount = 120;
        private bool _lowOverheadMode;
        private bool _autoCheckUpdates = true;
        private int _updateCheckIntervalIndex = 2; // Daily
        private bool _includePreReleases;
        private bool _hotkeysEnabled = true;
        private bool _hotkeysWindowFocused = true; // default to window-focused behaviour
        private bool _notificationsEnabled = true;
        private bool _gameNotificationsEnabled = true;
        private bool _modeChangeNotificationsEnabled = true;
        private bool _temperatureWarningsEnabled = true;
        
        // Power automation fields
        private bool _powerAutomationEnabled;
        private string _acFanPreset = "Auto";
        private string _acPerformanceMode = "Balanced";
        private string _batteryFanPreset = "Quiet";
        private string _batteryPerformanceMode = "Silent";
        
        private string _fanCleaningStatusText = Strings.Settings_CheckingHardware;
        private string _fanCleaningStatusIcon = "M12,2A10,10 0 0,1 22,12A10,10 0 0,1 12,22A10,10 0 0,1 2,12A10,10 0 0,1 12,2Z";
        private Brush _fanCleaningStatusColor = Brushes.Gray;
        private bool _canStartFanCleaning;
        private bool _isFanCleaningActive;
        private string _fanCleaningProgress = "";
        private int _fanCleaningProgressPercent;
        private CancellationTokenSource? _fanCleaningCts;
        
        // Driver status fields
        private string _driverStatusText = Strings.Settings_Checking;
        private string _driverStatusDetail = "";
        private Brush _driverStatusColor = Brushes.Gray;
        
        // System status fields for Settings view
        private string _fanBackend = Strings.Settings_Detecting;
        private bool _secureBootEnabled;
        private bool _pawnIOAvailable;
        private bool _oghInstalled;
        private string _resumeRecoveryStatus = Strings.SettingsViewModel_NoRecentResumeActivity;
        private string _resumeRecoverySummary = Strings.SettingsViewModel_NoTimelineSummary;
        private string _resumeRecoveryTimeline = Strings.SettingsViewModel_NoTimelineRecorded;
        private string _resumeRecoveryLastUpdated = Strings.SettingsViewModel_NoRecentResumeEvent;
        private string _modelIdentitySummary = Strings.Settings_ModelNotAnalyzed;
        private string _modelIdentityResolvedModel = "Unknown";
        private string _modelIdentityResolutionSource = "Unknown";
        private string _modelIdentityConfidence = "Unknown";
        private string _modelIdentityBadgeText = "Unknown";
        private string _modelIdentityBadgeTone = "warning";
        private string _modelIdentityWarningText = "";
        private bool _modelIdentityHasWarning;
        private string _modelIdentityKeyboardModel = "Unknown";
        private string _modelIdentityKeyboardSource = "Unknown";
        private string _modelIdentityKeyboardConfidence = "Unknown";
        private string _modelIdentityRawSummary = "";
        private string _modelIdentityCopySummary = "";
        
        // BIOS update fields
        private string _systemModel = "";
        private string _currentBiosVersion = "";
        private string _latestBiosVersion = "";
        private bool _biosUpdateAvailable;
        private string _biosDownloadUrl = "";
        private string _biosCheckStatus = Strings.Settings_BiosNotChecked;
        private bool _isBiosCheckInProgress;
        private Brush _biosStatusColor = Brushes.Gray;
        
        // Fan service for EC reset
        private readonly FanService? _fanService;

        // Settings search
        private string _settingsSearchQuery = "";

        // Profile scheduler
        private DispatcherTimer? _scheduleTimer;
        private string? _lastScheduleMinute; // track last checked HH:mm to fire rules once per minute
        private const string ScheduleTimerRegistryName = "SettingsScheduleEnforcement";

        public SettingsViewModel(LoggingService logging, ConfigurationService configService, 
            SystemInfoService systemInfoService, FanCleaningService fanCleaningService,
            BiosUpdateService biosUpdateService,
            ProfileExportService profileExportService,
            DiagnosticExportService diagnosticsExportService,
            Hardware.HpWmiBios? wmiBios = null,
            OmenKeyService? omenKeyService = null,
            OsdService? osdService = null,
            HardwareMonitoringService? hardwareMonitoringService = null,
            RuntimePollingCoordinator? pollingCoordinator = null,
            PowerAutomationService? powerAutomationService = null,
            FanService? fanService = null,
            ResumeRecoveryDiagnosticsService? resumeRecoveryDiagnostics = null,
            Hardware.DeviceCapabilities? detectedCapabilities = null)
        {
            _logging = logging;
            _configService = configService;
            _config = configService.Config;
            _systemInfoService = systemInfoService;
            _fanCleaningService = fanCleaningService;
            _biosUpdateService = biosUpdateService;
            _fanService = fanService;
            _wmiBios = wmiBios;
            _omenKeyService = omenKeyService;
            _osdService = osdService;
            _hardwareMonitoringService = hardwareMonitoringService;
            _pollingCoordinator = pollingCoordinator;
            _powerAutomationService = powerAutomationService;
            _profileExportService = profileExportService;
            _diagnosticsExportService = diagnosticsExportService;
            _resumeRecoveryDiagnostics = resumeRecoveryDiagnostics;
            _detectedCapabilities = detectedCapabilities;

            if (_hardwareMonitoringService != null)
            {
                _hardwareMonitoringService.CadenceChanged += (_, _) => RefreshMonitoringCadenceStatus();
            }

            if (_fanService != null)
            {
                _fanService.FanActivityStateChanged += (_, _) => RefreshMonitoringCadenceStatus();
            }

            // Load saved settings
            LoadSettings();

            if (_resumeRecoveryDiagnostics != null)
            {
                _resumeRecoveryDiagnostics.Updated += (_, _) =>
                {
                    Application.Current?.Dispatcher?.BeginInvoke(new Action(RefreshResumeRecoveryStatus));
                };
                RefreshResumeRecoveryStatus();
            }
            
            // Initialize power status
            RefreshPowerStatus();

            // Initialize commands
            OpenConfigFolderCommand = new RelayCommand(_ => OpenConfigFolder());
            OpenLogFolderCommand = new RelayCommand(_ => OpenLogFolder());
            OpenGitHubCommand = new RelayCommand(_ => OpenUrl("https://github.com/theantipopau/omencore"));
            OpenReleaseNotesCommand = new RelayCommand(_ => OpenUrl("https://github.com/theantipopau/omencore/releases"));
            OpenIssuesCommand = new RelayCommand(_ => OpenUrl("https://github.com/theantipopau/omencore/issues"));
            OpenDonateCommand = new RelayCommand(_ => OpenUrl("https://www.paypal.com/donate/?business=XH8CKYF8T7EBU&no_recurring=0&item_name=Thank+you+for+your+generous+donation%2C+this+will+allow+me+to+continue+developing+my+programs.&currency_code=AUD"));
            OpenHpSupportAssistantCommand = new RelayCommand(_ => OpenUrl("https://support.hp.com/drivers"));
            OpenHpDriversPageCommand = new RelayCommand(_ => OpenUrl("https://support.hp.com/drivers"));
            OpenOmenGamingHubCommand = new RelayCommand(_ => OpenUrl("https://apps.microsoft.com/detail/9nqdw009t0t0"));
            StartFanCleaningCommand = new AsyncRelayCommand(async _ => await StartFanCleaningAsync(), _ => CanStartFanCleaning && !IsFanCleaningActive);
            CancelFanCleaningCommand = new RelayCommand(_ => _fanCleaningCts?.Cancel(), _ => IsFanCleaningActive);
            ResetToDefaultsCommand = new RelayCommand(_ => ResetToDefaults());
            OpenSearchResultCommand = new RelayCommand(OpenSearchResult);
            InstallDriverCommand = new RelayCommand(_ => InstallDriver());
            RefreshDriverStatusCommand = new RelayCommand(_ => CheckDriverStatus());
            CheckBiosUpdatesCommand = new AsyncRelayCommand(async _ => await CheckBiosUpdatesAsync(), _ => !IsBiosCheckInProgress);
            DownloadBiosUpdateCommand = new RelayCommand(_ => DownloadBiosUpdate(), _ => BiosUpdateAvailable && !string.IsNullOrEmpty(BiosDownloadUrl));
            ScanBloatwareCommand = new AsyncRelayCommand(async _ => await ScanBloatwareAsync(), _ => !IsScanningBloatware);
            RemoveBloatwareCommand = new AsyncRelayCommand(async _ => await RemoveBloatwareAsync(), _ => !IsScanningBloatware && BloatwareCount > 0);
            NavigateToBloatwareCommand = new RelayCommand(_ => NavigateToBloatwareRequested?.Invoke());
            ResetEcToDefaultsCommand = new RelayCommand(_ => ResetEcToDefaults(), _ => _fanService != null);
            ImportProfileCommand = new AsyncRelayCommand(async _ => await ImportProfileAsync());
            ExportProfileCommand = new AsyncRelayCommand(async _ => await ExportProfileAsync());
            ExportDiagnosticsCommand = new AsyncRelayCommand(async _ => await ExportDiagnosticsAsync());
            RefreshBiosReliabilityCommand = new RelayCommand(_ => RefreshBiosReliability());
            CopyModelIdentitySummaryCommand = new RelayCommand(_ => CopyModelIdentitySummary());

            // Scheduler commands
            AddScheduleRuleCommand = new RelayCommand(_ =>
            {
                ScheduleRules.Add(new ScheduleRule());
                _config.ScheduleRules = ScheduleRules.ToList();
                _configService.Save(_config);
                UpdateScheduleTimerState();
            });
            RemoveScheduleRuleCommand = new RelayCommand(param =>
            {
                if (param is ScheduleRule rule)
                {
                    ScheduleRules.Remove(rule);
                    _config.ScheduleRules = ScheduleRules.ToList();
                    _configService.Save(_config);
                    UpdateScheduleTimerState();
                }
            });

            AddAutomationRuleCommand = new RelayCommand(_ =>
            {
                var item = new AutomationRuleEditorItem();
                AttachAutomationRule(item);
                AutomationRules.Add(item);
                PersistAutomationRules();
            });
            RemoveAutomationRuleCommand = new RelayCommand(param =>
            {
                if (param is AutomationRuleEditorItem rule)
                {
                    AutomationRules.Remove(rule);
                    PersistAutomationRules();
                }
            });

            // Load schedule rules from config; legacy display-name values ("静音"/"Тихий"/…)
            // persisted before the display/value split are re-normalized to canonical keys.
            foreach (var rule in _config.ScheduleRules)
            {
                OmenCore.Utils.ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);
                ScheduleRules.Add(rule);
            }

            foreach (var rule in _config.AutomationRules)
            {
                var item = AutomationRuleEditorItem.FromAutomationRule(rule);
                AttachAutomationRule(item);
                AutomationRules.Add(item);
            }

            UpdateScheduleTimerState();

            // Check fan cleaning availability
            CheckFanCleaningAvailability();
            
            // Check driver status
            CheckDriverStatus();
            
            // Load system status for Settings page
            LoadSystemStatus();
            RefreshModelIdentityStatus();
            RefreshMonitoringCadenceStatus();
            
            // Load system info for BIOS
            LoadSystemInfo();
        }

        #region General Settings

        public bool StartWithWindows
        {
            get => _startWithWindows;
            set
            {
                if (_startWithWindows != value)
                {
                    _startWithWindows = value;
                    OnPropertyChanged();
                    SetStartWithWindows(value);
                }
            }
        }

        public bool StartMinimized
        {
            get => _startMinimized;
            set
            {
                if (_startMinimized != value)
                {
                    _startMinimized = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool HeadlessMode
        {
            get => _headlessMode;
            set
            {
                if (_headlessMode != value)
                {
                    _headlessMode = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool LiteModeEnabled
        {
            get => _liteModeEnabled;
            set
            {
                if (_liteModeEnabled != value)
                {
                    _liteModeEnabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShowAdvancedControls));
                    SaveSettings();
                    LiteModeChanged?.Invoke(this, !_liteModeEnabled);
                }
            }
        }

        public bool ShowAdvancedControls => !_liteModeEnabled;

        public string[] QuickAccessActionOptions => new[]
        {
            Strings.SettingsView_QuickActionDisplayOff,
            Strings.SettingsView_QuickActionLockWindows,
            Strings.SettingsView_QuickActionDisabled
        };

        public string QuickAccessAction
        {
            get => _config.QuickAccessAction switch
            {
                "LockWindows" => Strings.SettingsView_QuickActionLockWindows,
                "Disabled" => Strings.SettingsView_QuickActionDisabled,
                _ => Strings.SettingsView_QuickActionDisplayOff
            };
            set
            {
                var normalized = value switch
                {
                    "LockWindows" or "Lock Windows" => "LockWindows",
                    var s when s == Strings.SettingsView_QuickActionLockWindows => "LockWindows",
                    "Disabled" => "Disabled",
                    var s when s == Strings.SettingsView_QuickActionDisabled => "Disabled",
                    _ => "DisplayOff"
                };

                if (!string.Equals(_config.QuickAccessAction, normalized, StringComparison.Ordinal))
                {
                    _config.QuickAccessAction = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool QuickPopupEnabled
        {
            get => _config.QuickPopupEnabled;
            set
            {
                if (_config.QuickPopupEnabled != value)
                {
                    _config.QuickPopupEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool LinkFanToPerformanceMode
        {
            get => _linkFanToPerformanceMode;
            set
            {
                if (_linkFanToPerformanceMode != value)
                {
                    _linkFanToPerformanceMode = value;
                    OnPropertyChanged();
                    SaveSettings();

                    // Keep runtime behavior in sync immediately; do not require restart.
                    if (Application.Current?.MainWindow?.DataContext is MainViewModel mainViewModel)
                    {
                        mainViewModel.RefreshLinkFanState();
                    }
                }
            }
        }

        public bool EnableStartupHardwareRestore
        {
            get => _enableStartupHardwareRestore;
            set
            {
                if (_enableStartupHardwareRestore != value)
                {
                    _enableStartupHardwareRestore = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupRestoreCategoryTogglesEnabled));
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public bool StartupRestoreCategoryTogglesEnabled => EnableStartupHardwareRestore;

        public bool RestoreMaxFanOnStartup
        {
            get => _restoreMaxFanOnStartup;
            set { if (_restoreMaxFanOnStartup != value) { _restoreMaxFanOnStartup = value; OnPropertyChanged(); } }
        }

        /// <summary>The board has HP's factory curve built in (GitHub #189) and can offer to run it.</summary>
        public bool AutomaticFanCurveAvailable =>
            _detectedCapabilities?.ModelConfig is { SupportsAutomaticFanCurve: true, ProductId: "8D87" };

        /// <summary>Saved immediately: the fan loop reads the config on every pass, so no restart or Apply is needed.</summary>
        public bool AutomaticFanCurveEnabled
        {
            get => _config.Features?.AutomaticFanCurveEnabled == true;
            set
            {
                if (AutomaticFanCurveEnabled == value) return;
                _config.Features ??= new FeaturePreferences();
                _config.Features.AutomaticFanCurveEnabled = value;
                _configService.Save(_config);
                OnPropertyChanged();
            }
        }

        public string[] MaxAutoReturnModeOptions { get; } = { "Off", "Cooldown", "Timer" };
        public int[] MaxAutoReturnTimerOptions { get; } = { 15, 30, 60 };

        /// <summary>"Off" (default), "Cooldown" or "Timer". Saved immediately: the fan loop reads it on every pass.</summary>
        public string MaxAutoReturnMode
        {
            get => _config.Features?.MaxAutoReturnMode ?? "Off";
            set
            {
                if (MaxAutoReturnMode == value) return;
                _config.Features ??= new FeaturePreferences();
                _config.Features.MaxAutoReturnMode = value;
                _configService.Save(_config);
                OnPropertyChanged();
                OnPropertyChanged(nameof(MaxAutoReturnUsesTimer));
            }
        }

        /// <summary>Experimental, restart required: skip the V1 level-20 hint when handing fans back to BIOS Auto (#227).</summary>
        public bool SkipV1FanLevelHint
        {
            get => _config.Features?.SkipV1FanLevelHint == true;
            set
            {
                if (SkipV1FanLevelHint == value) return;
                _config.Features ??= new FeaturePreferences();
                _config.Features.SkipV1FanLevelHint = value;
                _configService.Save(_config);
                OnPropertyChanged();
            }
        }

        public bool MaxAutoReturnUsesTimer => string.Equals(MaxAutoReturnMode, "Timer", StringComparison.OrdinalIgnoreCase);

        public int MaxAutoReturnTimerMinutes
        {
            get => _config.Features?.MaxAutoReturnTimerMinutes ?? 15;
            set
            {
                if (MaxAutoReturnTimerMinutes == value) return;
                _config.Features ??= new FeaturePreferences();
                _config.Features.MaxAutoReturnTimerMinutes = value;
                _configService.Save(_config);
                OnPropertyChanged();
            }
        }

        public bool StartupRestoreFansEnabled
        {
            get => _startupRestoreFansEnabled;
            set
            {
                if (_startupRestoreFansEnabled != value)
                {
                    _startupRestoreFansEnabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public bool StartupRestorePerformanceEnabled
        {
            get => _startupRestorePerformanceEnabled;
            set
            {
                if (_startupRestorePerformanceEnabled != value)
                {
                    _startupRestorePerformanceEnabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public bool StartupRestoreRgbEnabled
        {
            get => _startupRestoreRgbEnabled;
            set
            {
                if (_startupRestoreRgbEnabled != value)
                {
                    _startupRestoreRgbEnabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public bool StartupRestoreTuningEnabled
        {
            get => _startupRestoreTuningEnabled;
            set
            {
                if (_startupRestoreTuningEnabled != value)
                {
                    _startupRestoreTuningEnabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public bool AllowStartupRestoreOnOmen16OrVictus
        {
            get => _allowStartupRestoreOnOmen16OrVictus;
            set
            {
                if (_allowStartupRestoreOnOmen16OrVictus != value)
                {
                    _allowStartupRestoreOnOmen16OrVictus = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupHardwareRestoreStatus));
                    SaveSettings();
                }
            }
        }

        public string StartupHardwareRestoreStatus => EnableStartupHardwareRestore
            ? $"{StartupRestorePolicy.BuildSummary(BuildStartupRestorePreviewConfig())}. " +
              (AllowStartupRestoreOnOmen16OrVictus
                  ? Strings.Settings_GuardrailOverrideOn
                  : Strings.Settings_GuardrailOverrideOff)
            : Strings.Settings_RestoreDisabled;

        private AppConfig BuildStartupRestorePreviewConfig() => new()
        {
            EnableStartupHardwareRestore = EnableStartupHardwareRestore,
            StartupRestoreFansEnabled = StartupRestoreFansEnabled,
            RestoreMaxFanOnStartup = RestoreMaxFanOnStartup,
            StartupRestorePerformanceEnabled = StartupRestorePerformanceEnabled,
            StartupRestoreRgbEnabled = StartupRestoreRgbEnabled,
            StartupRestoreTuningEnabled = StartupRestoreTuningEnabled
        };

        public bool UseSoftwareRendering
        {
            get => _useSoftwareRendering;
            set
            {
                if (_useSoftwareRendering != value)
                {
                    _useSoftwareRendering = value;
                    OnPropertyChanged();
                    if (value)
                        App.EnableSoftwareRendering();
                    SaveSettings();
                }
            }
        }

        public bool ReduceMotion
        {
            get => _reduceMotion;
            set
            {
                if (_reduceMotion != value)
                {
                    _reduceMotion = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Selected UI language code. Applied on the next launch (see <c>AppConfig.Language</c>);
        /// the Settings row says so, so a user is not left wondering why nothing changed yet.
        /// Synced into the uninstall registry entry immediately, so uninstall/repair follow the
        /// choice even before the app restarts (see <c>InstallerLanguageSync</c>).
        /// </summary>
        public string SelectedLanguage
        {
            get => _language;
            set
            {
                string normalized = OmenCore.Localization.Language.Normalize(value);
                if (_language != normalized)
                {
                    _language = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                    OmenCore.Utils.InstallerLanguageSync.Sync(normalized);
                }
            }
        }

        public System.Collections.Generic.IReadOnlyList<OmenCore.Localization.LanguageOption> LanguageOptions =>
            OmenCore.Localization.Language.Supported
                .Select(option => option.Code == OmenCore.Localization.Language.SystemDefault
                    ? option with { Name = Strings.Language_SystemDefault }
                    : option)
                .ToList();

        /// <summary>
        /// Display scale for the shell. Applies immediately (the window owns the transform) and is
        /// saved, unlike the language, because a zoom can be judged on screen as it changes.
        /// </summary>
        public int UiScalePercent
        {
            get => _uiScalePercent;
            set
            {
                int normalized = OmenCore.Utils.UiScale.Normalize(value);
                if (_uiScalePercent != normalized)
                {
                    _uiScalePercent = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                    OmenCore.App.RequestUiScale(normalized);
                }
            }
        }

        public System.Collections.Generic.IReadOnlyList<int> UiScaleOptions =>
            OmenCore.Utils.UiScale.Steps;

        public bool MinimizeToTrayOnClose
        {
            get => _minimizeToTrayOnClose;
            set
            {
                if (_minimizeToTrayOnClose != value)
                {
                    _minimizeToTrayOnClose = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool StayOnTop
        {
            get => _stayOnTop;
            set
            {
                if (_stayOnTop != value)
                {
                    _stayOnTop = value;
                    OnPropertyChanged();
                    SaveSettings();

                    Application.Current?.Dispatcher?.BeginInvoke(() =>
                    {
                        if (Application.Current?.MainWindow != null)
                        {
                            Application.Current.MainWindow.Topmost = value;
                        }
                    });
                }
            }
        }

        #endregion

        #region Monitoring Settings

        public string HistoryCountText => string.Format(Strings.Settings_HistoryCountFormat, HistoryCount);

        public int HistoryCount
        {
            get => _historyCount;
            set
            {
                if (_historyCount != value)
                {
                    _historyCount = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HistoryCountText));
                    SaveSettings();
                }
            }
        }

        public bool LowOverheadMode
        {
            get => _lowOverheadMode;
            set
            {
                if (_lowOverheadMode != value)
                {
                    _lowOverheadMode = value;
                    OnPropertyChanged();
                    
                    // Apply immediately through the central cadence owner when available.
                    if (_pollingCoordinator != null)
                    {
                        _pollingCoordinator.SetLowOverheadMode(value);
                    }
                    else
                    {
                        _hardwareMonitoringService?.SetLowOverheadMode(value);
                    }
                    _logging.Info($"Low overhead mode {(value ? "enabled" : "disabled")}");
                    
                    // Raise event for MainViewModel to update MonitoringGraphsVisible
                    LowOverheadModeChanged?.Invoke(this, value);
                    RefreshMonitoringCadenceStatus();
                    
                    SaveSettings();
                }
            }
        }

        public string MonitoringCadenceTier
        {
            get
            {
                var intervalMs = _hardwareMonitoringService?.CurrentCadenceIntervalMs ?? 0;
                return intervalMs switch
                {
                    1000 => Strings.Settings_MonitorActive1s,
                    5000 => Strings.Settings_MonitorIdle5s,
                    10000 => Strings.Settings_MonitorTrayOnly10s,
                    > 0 => string.Format(Strings.Settings_MonitorCustomFormat, intervalMs),
                    _ => Strings.Settings_MonitorInitializing
                };
            }
        }

        public string MonitoringCadenceReason =>
            LocalizeCadenceReason(_hardwareMonitoringService?.CurrentCadenceReason);

        /// <summary>Maps Core's canonical cadence reason codes to UI sentences; unknown text passes through.</summary>
        private static string LocalizeCadenceReason(string? reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return Strings.Settings_CadenceReasonUnavailable;
            var colon = reason.IndexOf(':');
            var code = colon > 0 ? reason.Substring(0, colon).Trim() : reason.Trim();
            return code switch
            {
                "overlay-realtime" => Strings.Settings_CadenceReasonOverlay,
                "gpu-deep-idle" => Strings.Settings_CadenceReasonGpuIdle,
                "low-overhead/tray-only" => Strings.Settings_CadenceReasonLowOverheadTray,
                "low-overhead" => Strings.Settings_CadenceReasonLowOverhead,
                "ui-active" => Strings.Settings_CadenceReasonUiActive,
                "tray-only" => Strings.Settings_CadenceReasonTrayOnly,
                "idle-background" => Strings.Settings_CadenceReasonIdleBackground,
                _ => reason
            };
        }

        public string MonitoringCadenceBlockers
        {
            get
            {
                var blockers = new List<string>();
                var transition = _hardwareMonitoringService?.GetCadenceTransitionsSnapshot().LastOrDefault();
                var lowOverheadEnabled = transition?.LowOverheadMode ?? _lowOverheadMode;

                if (!lowOverheadEnabled)
                {
                    blockers.Add(Strings.Settings_BlockerLowOverheadOff);
                }

                if (transition != null)
                {
                    if (transition.UiWindowActive)
                    {
                        blockers.Add(Strings.Settings_BlockerWindowActive);
                    }

                    if (transition.OverlayRealtimeMode)
                    {
                        blockers.Add(Strings.Settings_BlockerOsdVisible);
                    }
                }

                if (_fanService?.IsDiagnosticModeActive == true)
                {
                    blockers.Add(Strings.Settings_BlockerFanDiag);
                }

                if (_fanService?.IsCurveActive == true)
                {
                    blockers.Add(Strings.Settings_BlockerCurve);
                }

                if (_fanService?.IsHoldActive == true)
                {
                    blockers.Add(Strings.Settings_BlockerHold);
                }

                return blockers.Count == 0
                    ? Strings.Settings_BlockerNone
                    : string.Join(", ", blockers.Distinct(StringComparer.Ordinal));
            }
        }

        private void RefreshMonitoringCadenceStatus()
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                OnPropertyChanged(nameof(MonitoringCadenceTier));
                OnPropertyChanged(nameof(MonitoringCadenceReason));
                OnPropertyChanged(nameof(MonitoringCadenceBlockers));
            }));
        }
        
        /// <summary>
        /// Event raised when low overhead mode changes, so MainViewModel can update UI
        /// </summary>
        public event EventHandler<bool>? LowOverheadModeChanged;
        public event EventHandler<bool>? LiteModeChanged;

        #endregion

        #region Hardware Worker Settings

        private bool _hardwareWorkerOrphanTimeoutEnabled = true;
        private int _hardwareWorkerOrphanTimeoutMinutes = 5;

        public bool HardwareWorkerOrphanTimeoutEnabled
        {
            get => _hardwareWorkerOrphanTimeoutEnabled;
            set
            {
                if (_hardwareWorkerOrphanTimeoutEnabled != value)
                {
                    _hardwareWorkerOrphanTimeoutEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public int HardwareWorkerOrphanTimeoutMinutes
        {
            get => _hardwareWorkerOrphanTimeoutMinutes;
            set
            {
                if (_hardwareWorkerOrphanTimeoutMinutes != value)
                {
                    _hardwareWorkerOrphanTimeoutMinutes = Math.Clamp(value, 1, 60);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HardwareWorkerOrphanTimeoutDisplay));
                    SaveSettings();
                }
            }
        }

        public string HardwareWorkerOrphanTimeoutDisplay => string.Format(Strings.SettingsView_MinutesFormat, HardwareWorkerOrphanTimeoutMinutes);

        #endregion

        #region Power Automation Settings

        public bool PowerAutomationEnabled
        {
            get => _powerAutomationEnabled;
            set
            {
                if (_powerAutomationEnabled != value)
                {
                    _powerAutomationEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Sync with PowerAutomationService at runtime
                    if (_powerAutomationService != null)
                    {
                        _powerAutomationService.IsEnabled = value;
                        _logging.Info($"PowerAutomationService.IsEnabled synced to {value}");
                    }
                }
            }
        }

        public string AcFanPreset
        {
            get => _acFanPreset;
            set
            {
                if (_acFanPreset != value)
                {
                    _acFanPreset = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Sync with PowerAutomationService at runtime
                    if (_powerAutomationService != null)
                    {
                        _powerAutomationService.AcFanPreset = value;
                    }
                }
            }
        }

        public string AcPerformanceMode
        {
            get => _acPerformanceMode;
            set
            {
                if (_acPerformanceMode != value)
                {
                    _acPerformanceMode = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Sync with PowerAutomationService at runtime
                    if (_powerAutomationService != null)
                    {
                        _powerAutomationService.AcPerformanceMode = value;
                    }
                }
            }
        }

        public string BatteryFanPreset
        {
            get => _batteryFanPreset;
            set
            {
                if (_batteryFanPreset != value)
                {
                    _batteryFanPreset = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Sync with PowerAutomationService at runtime
                    if (_powerAutomationService != null)
                    {
                        _powerAutomationService.BatteryFanPreset = value;
                    }
                }
            }
        }

        public string BatteryPerformanceMode
        {
            get => _batteryPerformanceMode;
            set
            {
                if (_batteryPerformanceMode != value)
                {
                    _batteryPerformanceMode = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Sync with PowerAutomationService at runtime
                    if (_powerAutomationService != null)
                    {
                        _powerAutomationService.BatteryPerformanceMode = value;
                    }
                }
            }
        }

        public string[] FanPresetOptions => new[] { "Auto", "Quiet", "Extreme", "Max" };
        public string[] PerformanceModeOptions => new[] { "Silent", "Balanced", "Performance", "Turbo" };

        /// <summary>
        /// Options for the schedule-rule dropdowns: the presets/modes actually configured in
        /// config.json, plus the leading "no change" entry. Driven by data instead of a hardcoded
        /// list, so a stored value always resolves to a real preset name. The previous inline
        /// ComboBoxItems offered names like "Silent"/"Gaming" that no performance mode or fan
        /// preset carries (defaults are Quiet/Balanced/Performance/Turbo|Max), so a saved choice
        /// could never be restored.
        /// </summary>
        // The fan list also carries the built-in "Auto" preset (FanService applies it at
        // runtime; it is not persisted in config.FanPresets) because a new rule's stock value
        // is "Auto" and the row must show it instead of an empty box.
        public System.Collections.Generic.IReadOnlyList<string> ScheduleFanPresetOptions =>
            BuildScheduleTokenOptions(new[] { "Auto" }.Concat(
                _config.FanPresets?.Select(p => p.Name) ?? System.Linq.Enumerable.Empty<string>()));

        /// <summary>Same as <see cref="ScheduleFanPresetOptions"/>, for performance modes.</summary>
        public System.Collections.Generic.IReadOnlyList<string> SchedulePerformanceModeOptions =>
            BuildScheduleTokenOptions(_config.PerformanceModes?.Select(m => m.Name));

        private static System.Collections.Generic.IReadOnlyList<string> BuildScheduleTokenOptions(
            System.Collections.Generic.IEnumerable<string?>? names)
        {
            // "" first = the "no change" entry; configured names keep their order, blanks and
            // case-duplicates are dropped.
            var list = new System.Collections.Generic.List<string> { string.Empty };
            if (names != null)
            {
                foreach (var name in names)
                {
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !list.Exists(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(name);
                    }
                }
            }

            return list;
        }

        private string _currentPowerStatus = "Unknown";
        public string CurrentPowerStatus
        {
            get => _currentPowerStatus;
            private set
            {
                if (_currentPowerStatus != value)
                {
                    _currentPowerStatus = value;
                    OnPropertyChanged();
                }
            }
        }
        
        /// <summary>
        /// Refresh the current power status display
        /// </summary>
        public void RefreshPowerStatus()
        {
            try
            {
                var powerStatus = System.Windows.Forms.SystemInformation.PowerStatus;
                CurrentPowerStatus = powerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online
                    ? "⚡ " + Strings.SettingsViewModel_AcPowerConnected
                    : "🔋 " + Strings.SettingsViewModel_OnBattery;
            }
            catch
            {
                CurrentPowerStatus = "Unknown";
            }
        }

        #endregion

        #region Update Settings

        public bool AutoCheckUpdates
        {
            get => _autoCheckUpdates;
            set
            {
                if (_autoCheckUpdates != value)
                {
                    _autoCheckUpdates = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public int UpdateCheckIntervalIndex
        {
            get => _updateCheckIntervalIndex;
            set
            {
                if (_updateCheckIntervalIndex != value)
                {
                    _updateCheckIntervalIndex = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool IncludePreReleases
        {
            get => _includePreReleases;
            set
            {
                if (_includePreReleases != value)
                {
                    _includePreReleases = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        #endregion

        #region Hotkeys Settings

        public bool HotkeysEnabled
        {
            get => _hotkeysEnabled;
            set
            {
                if (_hotkeysEnabled != value)
                {
                    _hotkeysEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Only register hotkeys while the OmenCore window is focused. Prevents global
        /// shortcuts from interfering with other applications (e.g. Ctrl+Shift+F in games).
        /// This setting is enabled by default.
        /// </summary>
        /// <summary>Supplied by the main view model: lists hotkeys another app is holding (empty when all work).</summary>
        public Func<string>? HotkeyFailureProvider { get; set; }

        public string HotkeyFailureText => HotkeyFailureProvider?.Invoke() ?? string.Empty;

        public bool HotkeyHasFailures => HotkeyFailureText.Length > 0;

        public bool HotkeysWindowFocused
        {
            get => _hotkeysWindowFocused;
            set
            {
                if (_hotkeysWindowFocused != value)
                {
                    _hotkeysWindowFocused = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Enables startup safe-mode guardrails that temporarily block risky hardware writes
        /// if monitoring is unstable shortly after launch.
        /// </summary>
        public bool StartupSafeModeGuardEnabled
        {
            get => _config.Features?.StartupSafeModeGuardEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.StartupSafeModeGuardEnabled != value)
                {
                    _config.Features.StartupSafeModeGuardEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Startup window (seconds) during which safe mode may auto-activate.
        /// </summary>
        public string StartupSafeModeWindowSecondsText => string.Format(Strings.Settings_SecondsFormat, StartupSafeModeWindowSeconds);

        public int StartupSafeModeWindowSeconds
        {
            get => _config.Features?.StartupSafeModeWindowSeconds ?? 180;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                var clamped = Math.Clamp(value, 30, 600);
                if (_config.Features.StartupSafeModeWindowSeconds != clamped)
                {
                    _config.Features.StartupSafeModeWindowSeconds = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StartupSafeModeWindowSecondsText));
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Number of consecutive monitoring timeouts required before startup safe mode activates.
        /// </summary>
        public int StartupSafeModeTimeoutThreshold
        {
            get => _config.Features?.StartupSafeModeTimeoutThreshold ?? 2;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                var clamped = Math.Clamp(value, 1, 10);
                if (_config.Features.StartupSafeModeTimeoutThreshold != clamped)
                {
                    _config.Features.StartupSafeModeTimeoutThreshold = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Experimental: allow firmware Fn+P profile cycle event mapping when available.
        /// Disabled by default because WMI event IDs vary by model.
        /// </summary>
        public bool EnableFirmwareFnPProfileCycle
        {
            get => _config.Features?.EnableFirmwareFnPProfileCycle ?? false;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.EnableFirmwareFnPProfileCycle != value)
                {
                    _config.Features.EnableFirmwareFnPProfileCycle = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"Experimental firmware Fn+P profile cycle {(value ? "enabled" : "disabled")}");
                }
            }
        }

        #endregion

        #region Notifications Settings

        public bool NotificationsEnabled
        {
            get => _notificationsEnabled;
            set
            {
                if (_notificationsEnabled != value)
                {
                    _notificationsEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    RefreshNotificationPreferences();
                }
            }
        }

        public bool GameNotificationsEnabled
        {
            get => _gameNotificationsEnabled;
            set
            {
                if (_gameNotificationsEnabled != value)
                {
                    _gameNotificationsEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    RefreshNotificationPreferences();
                }
            }
        }

        public bool ModeChangeNotificationsEnabled
        {
            get => _modeChangeNotificationsEnabled;
            set
            {
                if (_modeChangeNotificationsEnabled != value)
                {
                    _modeChangeNotificationsEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    RefreshNotificationPreferences();
                }
            }
        }

        public bool TemperatureWarningsEnabled
        {
            get => _temperatureWarningsEnabled;
            set
            {
                if (_temperatureWarningsEnabled != value)
                {
                    _temperatureWarningsEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    RefreshNotificationPreferences();
                }
            }
        }

        // Keep the live NotificationService in sync immediately; do not require a restart.
        // SettingsViewModel has no direct NotificationService reference, so this reaches
        // MainViewModel the same way RefreshLinkFanState() does elsewhere in this file.
        private static void RefreshNotificationPreferences()
        {
            if (Application.Current?.MainWindow?.DataContext is MainViewModel mainViewModel)
            {
                mainViewModel.RefreshNotificationPreferences();
            }
        }

        #endregion

        #region Feature Toggles

        public bool CorsairIntegrationEnabled
        {
            get => _config.Features?.CorsairIntegrationEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.CorsairIntegrationEnabled != value)
                {
                    _config.Features.CorsairIntegrationEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool LogitechIntegrationEnabled
        {
            get => _config.Features?.LogitechIntegrationEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.LogitechIntegrationEnabled != value)
                {
                    _config.Features.LogitechIntegrationEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool GameProfilesEnabled
        {
            get => _config.Features?.GameProfilesEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.GameProfilesEnabled != value)
                {
                    _config.Features.GameProfilesEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool KeyboardLightingEnabled
        {
            get => _config.Features?.KeyboardLightingEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.KeyboardLightingEnabled != value)
                {
                    _config.Features.KeyboardLightingEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool FanCurvesEnabled
        {
            get => _config.Features?.FanCurvesEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.FanCurvesEnabled != value)
                {
                    _config.Features.FanCurvesEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool FeaturePowerAutomationEnabled
        {
            get => _config.Features?.PowerAutomationEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.PowerAutomationEnabled != value)
                {
                    _config.Features.PowerAutomationEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        public bool AmbientLightingEnabled
        {
            get => _config.AmbientLighting?.Enabled ?? false;
            set
            {
                if (_config.AmbientLighting == null) _config.AmbientLighting = new AmbientLightingSettings();
                if (_config.AmbientLighting.Enabled != value)
                {
                    _config.AmbientLighting.Enabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        public float AmbientLightingSaturation
        {
            get => _config.AmbientLighting?.SaturationBoost ?? 1.2f;
            set
            {
                if (_config.AmbientLighting == null) _config.AmbientLighting = new AmbientLightingSettings();
                if (Math.Abs(_config.AmbientLighting.SaturationBoost - value) > 0.01f)
                {
                    _config.AmbientLighting.SaturationBoost = Math.Clamp(value, 0.5f, 2.0f);
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        public int AmbientLightingFps
        {
            get
            {
                var interval = _config.AmbientLighting?.UpdateIntervalMs ?? 33;
                return interval > 0 ? 1000 / interval : 30;
            }
            set
            {
                if (_config.AmbientLighting == null) _config.AmbientLighting = new AmbientLightingSettings();
                var newInterval = value > 0 ? 1000 / value : 33;
                if (_config.AmbientLighting.UpdateIntervalMs != newInterval)
                {
                    _config.AmbientLighting.UpdateIntervalMs = Math.Clamp(newInterval, 16, 200);
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool GpuSwitchingEnabled
        {
            get => _config.Features?.GpuSwitchingEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.GpuSwitchingEnabled != value)
                {
                    _config.Features.GpuSwitchingEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool UndervoltEnabled
        {
            get => _config.Features?.UndervoltEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.UndervoltEnabled != value)
                {
                    _config.Features.UndervoltEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool TrayTempDisplayEnabled
        {
            get => _config.Features?.TrayTempDisplayEnabled ?? true;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.TrayTempDisplayEnabled != value)
                {
                    _config.Features.TrayTempDisplayEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"Tray temperature display {(value ? "enabled" : "disabled")}");
                    
                    // Immediately refresh tray icon to reflect the change
                    App.TrayIcon?.RefreshTrayIcon();
                }
            }
        }

        /// <summary>
        /// When true, OmenCore will attempt direct HID access for Corsair devices
        /// and will *not* fall back to iCUE. This may improve iCUE-free operation
        /// for some devices but can reduce compatibility on others.
        /// </summary>
        public bool CorsairDisableIcueFallback
        {
            get => _config.CorsairDisableIcueFallback;
            set
            {
                if (_config.CorsairDisableIcueFallback != value)
                {
                    _config.CorsairDisableIcueFallback = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"Corsair iCUE fallback {(value ? "disabled (HID-only mode)" : "enabled (iCUE fallback allowed)")}");
                }
            }
        }

        public bool TelemetryEnabled
        {
            get => _config.TelemetryEnabled;
            set
            {
                if (_config.TelemetryEnabled != value)
                {
                    _config.TelemetryEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"Telemetry {(value ? "enabled" : "disabled")} by user");
                }
            }
        }

        public bool OmenKeyInterceptionEnabled
        {
            get => _config.Features?.OmenKeyInterceptionEnabled ?? false;
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.OmenKeyInterceptionEnabled != value)
                {
                    _config.Features.OmenKeyInterceptionEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Start or stop the OMEN key service at runtime
                    if (_omenKeyService != null)
                    {
                        if (value)
                        {
                            _omenKeyService.StartInterception();
                            _logging.Info("OMEN key interception started (user enabled)");
                        }
                        else
                        {
                            _omenKeyService.StopInterception();
                            _logging.Info("OMEN key interception stopped (user disabled)");
                        }
                    }
                }
            }
        }

        public string OmenKeyAction
        {
            get => NormalizeOmenKeyAction(_config.Features?.OmenKeyAction);
            set
            {
                if (_config.Features == null) _config.Features = new FeaturePreferences();
                if (_config.Features.OmenKeyAction != value)
                {
                    _config.Features.OmenKeyAction = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(OmenKeyLaunchesApp));
                    SaveSettings();
                }
            }
        }

        // Key = the string stored in config, Value = what the list shows. ToggleFanMode and
        // TogglePerformanceMode are older aliases of the Cycle actions; the getter maps them so a
        // saved alias still selects its entry.
        public IReadOnlyList<KeyValuePair<string, string>> OmenKeyActionOptions =>
            OmenKeyActionChoices.Select(c => new KeyValuePair<string, string>(c.Key, LocalizeOmenKeyAction(c.Key))).ToList();

        /// <summary>Display labels for the OMEN-key action selector; the stored keys stay canonical.</summary>
        private static string LocalizeOmenKeyAction(string key) => key switch
        {
            "ShowQuickPopup" => Strings.OmenKeyAction_ShowQuickPopup,
            "ShowWindow" => Strings.OmenKeyAction_ShowWindow,
            "CyclePerformance" => Strings.OmenKeyAction_CyclePerformance,
            "CycleFanMode" => Strings.OmenKeyAction_CycleFanMode,
            "ToggleMaxCooling" => Strings.OmenKeyAction_ToggleMaxCooling,
            "ToggleOsd" => Strings.OmenKeyAction_ToggleOsd,
            "LaunchExternalApp" => Strings.OmenKeyAction_LaunchExternalApp,
            "DoNothing" => Strings.OmenKeyAction_DoNothing,
            _ => key
        };

        internal static readonly IReadOnlyList<KeyValuePair<string, string>> OmenKeyActionChoices = new[]
        {
            new KeyValuePair<string, string>("ShowQuickPopup", "Open the quick panel"),
            new KeyValuePair<string, string>("ShowWindow", "Show or hide OmenCore"),
            new KeyValuePair<string, string>("CyclePerformance", "Cycle performance modes"),
            new KeyValuePair<string, string>("CycleFanMode", "Cycle fan modes"),
            new KeyValuePair<string, string>("ToggleMaxCooling", "Max cooling on / off"),
            new KeyValuePair<string, string>("ToggleOsd", "Show or hide the on-screen display"),
            new KeyValuePair<string, string>("LaunchExternalApp", "Launch an app"),
            new KeyValuePair<string, string>("DoNothing", Strings.S2_OsdActionDoNothing),
        };

        internal static string NormalizeOmenKeyAction(string? action) => action switch
        {
            "ToggleFanMode" => "CycleFanMode",
            "TogglePerformanceMode" => "CyclePerformance",
            null or "" => "ShowQuickPopup",
            _ => action
        };

        public bool OmenKeyLaunchesApp => OmenKeyAction == "LaunchExternalApp";

        public string OmenKeyExternalApp
        {
            get => _config.OmenKeyExternalApp ?? "";
            set
            {
                if ((_config.OmenKeyExternalApp ?? "") != value)
                {
                    _config.OmenKeyExternalApp = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public string OmenKeyExternalArgs
        {
            get => _config.OmenKeyExternalArgs ?? "";
            set
            {
                if ((_config.OmenKeyExternalArgs ?? "") != value)
                {
                    _config.OmenKeyExternalArgs = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool ExperimentalEcKeyboardEnabled
        {
            get => _config.ExperimentalEcKeyboardEnabled;
            set
            {
                if (_config.ExperimentalEcKeyboardEnabled != value)
                {
                    // Show warning dialog before enabling
                    if (value)
                    {
                        var result = MessageBox.Show(
                            Strings.Settings_EcDangerBody,
                            Strings.Settings_EcDangerTitle,
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Stop,
                            MessageBoxResult.No);
                        
                        if (result != MessageBoxResult.Yes)
                        {
                            return; // User cancelled
                        }
                        
                        _logging.Warn("⚠️ User enabled experimental EC keyboard writes - system crash/display risk!");
                    }
                    
                    _config.ExperimentalEcKeyboardEnabled = value;
                    
                    // Update the static flag immediately so EC writes work without restart
                    Hardware.PawnIOEcAccess.EnableExperimentalKeyboardWrites = value;
                    _logging.Info($"EC keyboard writes flag updated at runtime: {value}");
                    
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        public bool ExclusiveEcAccessDiagnosticsEnabled
        {
            get => _config.ExclusiveEcAccessDiagnosticsEnabled;
            set
            {
                if (_config.ExclusiveEcAccessDiagnosticsEnabled != value)
                {
                    // Show warning dialog before enabling
                    if (value)
                    {
                        var result = MessageBox.Show(
                            Strings.S2_ExclusiveEcBody,
                            Strings.S2_ExclusiveEcTitle,
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning,
                            MessageBoxResult.No);
                        
                        if (result != MessageBoxResult.Yes)
                        {
                            return; // User cancelled
                        }
                        
                        _logging.Warn("⚠️ Exclusive EC access diagnostics enabled - may interfere with other apps");
                    }
                    
                    _config.ExclusiveEcAccessDiagnosticsEnabled = value;
                    
                    // Update the static flags immediately
                    Hardware.PawnIOEcAccess.EnableExclusiveEcAccessDiagnostics = value;
                    _logging.Info($"Exclusive EC diagnostics flag updated at runtime: {value}");
                    
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        /// <summary>
        /// Available keyboard backend options for the dropdown.
        /// </summary>
        public string[] KeyboardBackendOptions => new[] { "Auto", "WmiBios", "Wmi", "Ec" };
        
        /// <summary>
        /// User's preferred keyboard backend. Forces specific backend if available.
        /// </summary>
        public string PreferredKeyboardBackend
        {
            get => _config.PreferredKeyboardBackend;
            set
            {
                if (_config.PreferredKeyboardBackend != value)
                {
                    // Warn if selecting EC without experimental enabled
                    if (value == "Ec" && !_config.ExperimentalEcKeyboardEnabled)
                    {
                        var result = MessageBox.Show(
                            Strings.Settings_EcBackendBody,
                            Strings.Settings_EcBackendTitle,
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning,
                            MessageBoxResult.No);
                        
                        if (result == MessageBoxResult.Yes)
                        {
                            // Enable EC first, then set backend
                            _config.ExperimentalEcKeyboardEnabled = true;
                            OnPropertyChanged(nameof(ExperimentalEcKeyboardEnabled));
                        }
                        else
                        {
                            return; // User cancelled, don't change backend
                        }
                    }
                    
                    _config.PreferredKeyboardBackend = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    _logging.Info($"Keyboard backend preference changed to: {value}");
                    
                    // Note: Service restart required for change to take effect
                    ShowStatus(string.Format(Strings.S2_KeyboardBackendSetFormat, value), isError: false);
                }
            }
        }
        
        /// <summary>
        /// Invert RGB zone order for OMEN Max 16 light bar (zones run right-to-left).
        /// When enabled: Zone 1 = Right, Zone 4 = Left
        /// </summary>
        public bool InvertRgbZoneOrder
        {
            get => _config.InvertRgbZoneOrder;
            set
            {
                if (_config.InvertRgbZoneOrder != value)
                {
                    _config.InvertRgbZoneOrder = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"RGB zone order inversion: {(value ? "Enabled" : "Disabled")} (for light bar compatibility)");
                }
            }
        }

        #endregion

        #region OSD Settings

        public bool OsdEnabled
        {
            get => _config.Osd?.Enabled ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                if (_config.Osd.Enabled != value)
                {
                    _config.Osd.Enabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    
                    // Enable or disable the OSD service at runtime
                    if (_osdService != null)
                    {
                        if (value)
                        {
                            _osdService.Initialize();
                            _logging.Info("OSD overlay initialized (user enabled)");
                        }
                        else
                        {
                            _osdService.Shutdown();
                            _logging.Info("OSD overlay shutdown (user disabled)");
                        }
                    }
                }
            }
        }

        public string OsdPosition
        {
            get => _config.Osd?.Position ?? "TopLeft";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                if (_config.Osd.Position != value)
                {
                    _config.Osd.Position = value;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public string[] OsdPositionOptions => new[] { "TopLeft", "TopCenter", "TopRight", "BottomLeft", "BottomCenter", "BottomRight" };

        public string OsdMonitorTarget
        {
            get => _config.Osd?.MonitorTarget ?? "ActiveWindow";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();

                var normalized = string.IsNullOrWhiteSpace(value) ? "ActiveWindow" : value.Trim();
                if (!normalized.Equals("Primary", StringComparison.OrdinalIgnoreCase) &&
                    !normalized.Equals("ActiveWindow", StringComparison.OrdinalIgnoreCase) &&
                    !normalized.Equals("MouseCursor", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "ActiveWindow";
                }

                if (!_config.Osd.MonitorTarget.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _config.Osd.MonitorTarget = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public string[] OsdMonitorTargetOptions => new[] { "Primary", "ActiveWindow", "MouseCursor" };

        public string OsdDensityMode
        {
            get => _config.Osd?.DensityMode ?? "Balanced";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();

                var normalized = string.IsNullOrWhiteSpace(value) ? "Balanced" : value.Trim();
                if (!normalized.Equals("Compact", StringComparison.OrdinalIgnoreCase) &&
                    !normalized.Equals("Balanced", StringComparison.OrdinalIgnoreCase) &&
                    !normalized.Equals("Comfortable", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "Balanced";
                }

                if (!_config.Osd.DensityMode.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _config.Osd.DensityMode = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public string[] OsdDensityModeOptions => new[] { "Compact", "Balanced", "Comfortable" };

        public string OsdHotkey
        {
            get => _config.Osd?.ToggleHotkey ?? "Ctrl+Shift+F12";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                
                // v2.8.6: Validate that bare function keys aren't used — they steal system shortcuts
                var trimmed = value?.Trim() ?? "";
                if (!string.IsNullOrEmpty(trimmed) && !trimmed.Contains('+') && 
                    trimmed.StartsWith("F", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(trimmed.AsSpan(1), out _))
                {
                    // Bare function key like "F2" — auto-prefix with Ctrl+Shift
                    trimmed = $"Ctrl+Shift+{trimmed}";
                    _logging?.Warn($"OSD hotkey '{value}' is a bare function key — changed to '{trimmed}' to avoid stealing Fn+F-key shortcuts");
                }
                
                if (_config.Osd.ToggleHotkey != trimmed)
                {
                    _config.Osd.ToggleHotkey = trimmed;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public int OsdHotkeyToastDurationMs
        {
            get => _config.Osd?.HotkeyToastDurationMs ?? 2200;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                var clamped = Math.Clamp(value, 800, 6000);
                if (_config.Osd.HotkeyToastDurationMs != clamped)
                {
                    _config.Osd.HotkeyToastDurationMs = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public int OsdHotkeyToastScalePercent
        {
            get => _config.Osd?.HotkeyToastScalePercent ?? 100;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                var clamped = Math.Clamp(value, 80, 140);
                if (_config.Osd.HotkeyToastScalePercent != clamped)
                {
                    _config.Osd.HotkeyToastScalePercent = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public bool OsdHotkeyToastCompact
        {
            get => _config.Osd?.HotkeyToastCompact ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                if (_config.Osd.HotkeyToastCompact != value)
                {
                    _config.Osd.HotkeyToastCompact = value;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public string OsdHotkeyToastAccent
        {
            get => _config.Osd?.HotkeyToastAccent ?? "Auto";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                var normalized = string.IsNullOrWhiteSpace(value) ? "Auto" : value.Trim();
                if (_config.Osd.HotkeyToastAccent != normalized)
                {
                    _config.Osd.HotkeyToastAccent = normalized;
                    OnPropertyChanged();
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        public string[] OsdHotkeyToastAccentOptions => new[] { "Auto", "Cyan", "Orange", "Teal", "Magenta" };
        
        /// <summary>
        /// Notify OSD service that settings have changed so it can update the overlay live
        /// </summary>
        private void NotifyOsdSettingsChanged()
        {
            _osdService?.UpdateSettings();
        }

        public bool OsdShowCpuTemp
        {
            get => _config.Osd?.ShowCpuTemp ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowCpuTemp = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowThermalsGroup
        {
            get => _config.Osd?.ShowThermalsGroup ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowThermalsGroup = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowPerformanceGroup
        {
            get => _config.Osd?.ShowPerformanceGroup ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowPerformanceGroup = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowNetworkGroup
        {
            get => _config.Osd?.ShowNetworkGroup ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowNetworkGroup = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowSystemGroup
        {
            get => _config.Osd?.ShowSystemGroup ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowSystemGroup = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowGpuTemp
        {
            get => _config.Osd?.ShowGpuTemp ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowGpuTemp = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowCpuLoad
        {
            get => _config.Osd?.ShowCpuLoad ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowCpuLoad = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowGpuLoad
        {
            get => _config.Osd?.ShowGpuLoad ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowGpuLoad = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowFanSpeed
        {
            get => _config.Osd?.ShowFanSpeed ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowFanSpeed = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowRamUsage
        {
            get => _config.Osd?.ShowRamUsage ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowRamUsage = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowFps
        {
            get => _config.Osd?.ShowFps ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowFps = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowFanMode
        {
            get => _config.Osd?.ShowFanMode ?? true;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowFanMode = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowPerformanceMode
        {
            get => _config.Osd?.ShowPerformanceMode ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowPerformanceMode = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowFrametime
        {
            get => _config.Osd?.ShowFrametime ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowFrametime = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowTime
        {
            get => _config.Osd?.ShowTime ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowTime = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowGpuPower
        {
            get => _config.Osd?.ShowGpuPower ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowGpuPower = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowCpuPower
        {
            get => _config.Osd?.ShowCpuPower ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowCpuPower = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowNetworkLatency
        {
            get => _config.Osd?.ShowNetworkLatency ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowNetworkLatency = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowVramUsage
        {
            get => _config.Osd?.ShowVramUsage ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowVramUsage = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowNetworkUpload
        {
            get => _config.Osd?.ShowNetworkUpload ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowNetworkUpload = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowNetworkDownload
        {
            get => _config.Osd?.ShowNetworkDownload ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowNetworkDownload = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowBattery
        {
            get => _config.Osd?.ShowBattery ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowBattery = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowCpuClock
        {
            get => _config.Osd?.ShowCpuClock ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowCpuClock = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        public bool OsdShowGpuClock
        {
            get => _config.Osd?.ShowGpuClock ?? false;
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                _config.Osd.ShowGpuClock = value;
                OnPropertyChanged();
                SaveSettings();
                NotifyOsdSettingsChanged();
            }
        }

        /// <summary>
        /// OSD Layout: "Vertical" (default) or "Horizontal"
        /// </summary>
        public string OsdLayout
        {
            get => _config.Osd?.Layout ?? "Vertical";
            set
            {
                if (_config.Osd == null) _config.Osd = new OsdSettings();
                if (_config.Osd.Layout != value)
                {
                    _config.Osd.Layout = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsOsdHorizontalLayout));
                    SaveSettings();
                    NotifyOsdSettingsChanged();
                }
            }
        }

        /// <summary>
        /// Helper for checkbox binding - true when layout is horizontal
        /// </summary>
        public bool IsOsdHorizontalLayout
        {
            get => OsdLayout == "Horizontal";
            set
            {
                OsdLayout = value ? "Horizontal" : "Vertical";
            }
        }

        #endregion

        #region Battery Settings

        public bool BatteryChargeLimitEnabled
        {
            get => _config.Battery?.ChargeLimitEnabled ?? false;
            set
            {
                if (_config.Battery == null) _config.Battery = new BatterySettings();
                if (_config.Battery.ChargeLimitEnabled != value)
                {
                    _config.Battery.ChargeLimitEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    // Apply battery care mode immediately
                    ApplyBatteryChargeLimit(value, BatteryChargeThresholdPercent);
                }
            }
        }

        public int BatteryChargeThresholdPercent
        {
            get => _config.Battery?.ChargeThresholdPercent ?? 80;
            set
            {
                if (_config.Battery == null) _config.Battery = new BatterySettings();
                var clamped = Math.Clamp(value, 60, 100);
                if (_config.Battery.ChargeThresholdPercent != clamped)
                {
                    _config.Battery.ChargeThresholdPercent = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                    // Apply if enabled
                    if (BatteryChargeLimitEnabled)
                    {
                        ApplyBatteryChargeLimit(true, clamped);
                    }
                }
            }
        }

        private void ApplyBatteryChargeLimit(bool enabled, int thresholdPercent = 80)
        {
            try
            {
                if (_wmiBios == null)
                {
                    _logging.Warn("Cannot apply battery charge limit: WMI BIOS not available");
                    ShowStatus(Strings.S2_BatteryCareUnavailableBody, isError: true);
                    return;
                }
                
                // Set battery care mode via WMI BIOS
                // When enabled: limit charging to 80%
                // When disabled: allow full charge to 100%
                bool success = _wmiBios.SetBatteryCareMode(enabled);
                
                if (success)
                {
                    // Verify by reading back the setting
                    var currentMode = _wmiBios.GetBatteryCareMode();
                    if (currentMode == enabled)
                    {
                        _logging.Info($"✓ Battery charge limit: {(enabled ? $"Enabled {thresholdPercent}% limit" : "Disabled (full charge)")}");
                    }
                    else
                    {
                        _logging.Warn($"⚠ Battery charge limit command succeeded but verification failed. " +
                                      $"Requested: {(enabled ? "80%" : "100%")}, Current: {(currentMode == true ? "80%" : currentMode == false ? "100%" : "unknown")}");
                    }
                }
                else
                {
                    _logging.Warn("Battery charge limit WMI command returned failure");
                    ShowStatus(Strings.S2_BatteryCareFailedBody, isError: true);
                }
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to apply battery charge limit: {ex.Message}", ex);
                ShowStatus(string.Format(Strings.S2_BatteryCareErrorBodyFormat, ex.Message), isError: true);
            }
        }

        #endregion

        #region Fan Hysteresis Settings

        public bool FanHysteresisEnabled
        {
            get => _config.FanHysteresis?.Enabled ?? true;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                if (_config.FanHysteresis.Enabled != value)
                {
                    _config.FanHysteresis.Enabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public double FanHysteresisDeadZone
        {
            get => _config.FanHysteresis?.DeadZone ?? 3.0;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                if (Math.Abs(_config.FanHysteresis.DeadZone - value) > 0.01)
                {
                    _config.FanHysteresis.DeadZone = Math.Max(0, Math.Min(10, value));
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public double FanHysteresisRampUpDelay
        {
            get => _config.FanHysteresis?.RampUpDelay ?? 0.5;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                if (Math.Abs(_config.FanHysteresis.RampUpDelay - value) > 0.01)
                {
                    _config.FanHysteresis.RampUpDelay = Math.Max(0, Math.Min(10, value));
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public double FanHysteresisRampDownDelay
        {
            get => _config.FanHysteresis?.RampDownDelay ?? 3.0;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                if (Math.Abs(_config.FanHysteresis.RampDownDelay - value) > 0.01)
                {
                    _config.FanHysteresis.RampDownDelay = Math.Max(0, Math.Min(30, value));
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Thermal protection threshold in °C. Default 90°C, range 70-95°C.
        /// Fans will ramp up when temps exceed this threshold.
        /// v2.8.0: Raised max from 90 to 95 for high-power laptops that naturally run hot.
        /// </summary>
        public double ThermalProtectionThreshold
        {
            get => _config.FanHysteresis?.ThermalProtectionThreshold ?? 90.0;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                var clamped = Math.Max(70, Math.Min(95, value));
                if (Math.Abs(_config.FanHysteresis.ThermalProtectionThreshold - clamped) > 0.1)
                {
                    _config.FanHysteresis.ThermalProtectionThreshold = clamped;
                    OnPropertyChanged();

                    // Keep the emergency threshold at least 2°C above this one so a raised ramp
                    // threshold can't leave the emergency override sitting at or below it.
                    if (_config.FanHysteresis.ThermalEmergencyThreshold < clamped + 2.0)
                    {
                        ThermalEmergencyThreshold = clamped + 2.0;
                    }

                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Enable/disable thermal protection override.
        /// When disabled, fans will NEVER be automatically overridden by thermal protection —
        /// this includes both the gradual ramp-up and the hard "emergency" 100% override, even
        /// for a custom fan curve. The user takes full responsibility for thermal management.
        /// </summary>
        public bool ThermalProtectionEnabled
        {
            get => _config.FanHysteresis?.ThermalProtectionEnabled ?? true;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                if (_config.FanHysteresis.ThermalProtectionEnabled != value)
                {
                    _config.FanHysteresis.ThermalProtectionEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Emergency (hard 100%) thermal protection threshold in °C. Default 95°C, range 90-99°C.
        /// Kept at least 2°C above <see cref="ThermalProtectionThreshold"/> so the two can't invert.
        /// Only takes effect while <see cref="ThermalProtectionEnabled"/> is true.
        /// </summary>
        public double ThermalEmergencyThreshold
        {
            get => _config.FanHysteresis?.ThermalEmergencyThreshold ?? 95.0;
            set
            {
                if (_config.FanHysteresis == null) _config.FanHysteresis = new FanHysteresisSettings();
                var clamped = Math.Max(90.0, Math.Min(99.0, value));
                clamped = Math.Max(clamped, ThermalProtectionThreshold + 2.0);
                if (Math.Abs(_config.FanHysteresis.ThermalEmergencyThreshold - clamped) > 0.1)
                {
                    _config.FanHysteresis.ThermalEmergencyThreshold = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }
        
        public int MaxFanLevelOverride
        {
            get => _config.MaxFanLevelOverride;
            set
            {
                int clamped = Math.Max(0, Math.Min(100, value));
                if (_config.MaxFanLevelOverride != clamped)
                {
                    _config.MaxFanLevelOverride = clamped;
                    OnPropertyChanged();
                    SaveSettings();
                    _logging.Info($"Max fan level override set to {clamped} (0 = auto-detect, requires restart)");
                }
            }
        }

        #endregion

        #region Fan Cleaning

        public string FanCleaningStatusText
        {
            get => _fanCleaningStatusText;
            set { _fanCleaningStatusText = value; OnPropertyChanged(); }
        }

        public string FanCleaningStatusIcon
        {
            get => _fanCleaningStatusIcon;
            set { _fanCleaningStatusIcon = value; OnPropertyChanged(); }
        }

        public Brush FanCleaningStatusColor
        {
            get => _fanCleaningStatusColor;
            set { _fanCleaningStatusColor = value; OnPropertyChanged(); }
        }

        public bool CanStartFanCleaning
        {
            get => _canStartFanCleaning;
            set 
            { 
                _canStartFanCleaning = value; 
                OnPropertyChanged();
                (StartFanCleaningCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        public bool IsFanCleaningActive
        {
            get => _isFanCleaningActive;
            set 
            { 
                _isFanCleaningActive = value;
                OnPropertyChanged();
                (StartFanCleaningCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (CancelFanCleaningCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        public string FanCleaningProgress
        {
            get => _fanCleaningProgress;
            set { _fanCleaningProgress = value; OnPropertyChanged(); }
        }

        public int FanCleaningProgressPercent
        {
            get => _fanCleaningProgressPercent;
            set { _fanCleaningProgressPercent = value; OnPropertyChanged(); }
        }

        #endregion

        #region Data & About

        public string ConfigFolderPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmenCore");

        public string LogFolderPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenCore", "logs");

        public string AppVersion => AppVersionProvider.GetVersionString();

        #endregion

        #region Commands

        public ICommand OpenConfigFolderCommand { get; }
        public ICommand OpenLogFolderCommand { get; }
        public ICommand OpenGitHubCommand { get; }
        public ICommand OpenReleaseNotesCommand { get; }
        public ICommand OpenIssuesCommand { get; }
        public ICommand OpenDonateCommand { get; }
        public ICommand OpenHpSupportAssistantCommand { get; }
        public ICommand OpenHpDriversPageCommand { get; }
        public ICommand OpenOmenGamingHubCommand { get; }
        public ICommand StartFanCleaningCommand { get; }
        public ICommand CancelFanCleaningCommand { get; }
        public ICommand ResetToDefaultsCommand { get; }
        public ICommand InstallDriverCommand { get; }
        public ICommand RefreshDriverStatusCommand { get; }
        public ICommand CheckBiosUpdatesCommand { get; }
        public ICommand DownloadBiosUpdateCommand { get; }
        public ICommand ResetEcToDefaultsCommand { get; }
        public ICommand ImportProfileCommand { get; }
        public ICommand ExportProfileCommand { get; }
        public ICommand ExportDiagnosticsCommand { get; }
        public ICommand RefreshBiosReliabilityCommand { get; }
        public ICommand CopyModelIdentitySummaryCommand { get; }
        public ICommand AddScheduleRuleCommand { get; }
        public ICommand RemoveScheduleRuleCommand { get; }
        public ICommand AddAutomationRuleCommand { get; }
        public ICommand RemoveAutomationRuleCommand { get; }

        #endregion

        #region Inline status

        // Audit item 5: results of non-destructive actions show here instead of in a modal MessageBox.
        // Yes/No confirmations for destructive actions stay dialogs.
        private string _settingsStatus = string.Empty;
        private bool _settingsStatusIsError;
        private System.Windows.Threading.DispatcherTimer? _settingsStatusTimer;

        public string SettingsStatus
        {
            get => _settingsStatus;
            private set { if (SetProperty(ref _settingsStatus, value)) OnPropertyChanged(nameof(HasSettingsStatus)); }
        }

        public bool SettingsStatusIsError
        {
            get => _settingsStatusIsError;
            private set => SetProperty(ref _settingsStatusIsError, value);
        }

        public bool HasSettingsStatus => !string.IsNullOrEmpty(_settingsStatus);

        public ICommand DismissSettingsStatusCommand => new RelayCommand(_ => SettingsStatus = string.Empty);

        private void ShowStatus(string message, bool isError)
        {
            DispatcherHelper.RunOnUiThread(() =>
            {
                SettingsStatusIsError = isError;
                SettingsStatus = message;
                _settingsStatusTimer ??= new System.Windows.Threading.DispatcherTimer();
                _settingsStatusTimer.Stop();
                _settingsStatusTimer.Interval = TimeSpan.FromSeconds(isError ? 20 : 8);
                _settingsStatusTimer.Tick -= OnSettingsStatusTimeout;
                _settingsStatusTimer.Tick += OnSettingsStatusTimeout;
                _settingsStatusTimer.Start();
            });
        }

        private void OnSettingsStatusTimeout(object? sender, EventArgs e)
        {
            _settingsStatusTimer?.Stop();
            SettingsStatus = string.Empty;
        }

        #endregion

        #region Search

        public string SettingsSearchQuery
        {
            get => _settingsSearchQuery;
            set
            {
                if (_settingsSearchQuery != value)
                {
                    _settingsSearchQuery = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SettingsSearchVisible));
                    OnPropertyChanged(nameof(SettingsSearchResults));
                }
            }
        }

        public bool SettingsSearchVisible => !string.IsNullOrWhiteSpace(_settingsSearchQuery);

        // TabName/Description are canonical English and must match the TabItem headers in SettingsView.xaml,
        // in SettingsTabs order: a result opens its tab by index, and SettingsSearchCatalogTests checks that
        // mapping. TabLocal/DescriptionLocal resolve through the localization catalogs at query time so the
        // results list reads in the UI language; Terms carry both English and Chinese keywords so a query
        // matches whatever language the user types in.
        internal static readonly string[] SettingsTabs = { "Status", "General", "Advanced", "Appearance", "About", "Scheduler" };

        internal static readonly (string Term, string TabName, string Description, Func<string> TabLocal, Func<string> DescriptionLocal)[] _searchCatalog = new (string Term, string TabName, string Description, Func<string> TabLocal, Func<string> DescriptionLocal)[]
        {
            ("driver 驱动", "Status", "PawnIO driver status", () => Strings.SettingsSearch_TabStatus, () => Strings.SettingsSearch_DriverStatus),
            ("bios 固件", "Status", "BIOS WMI reliability", () => Strings.SettingsSearch_TabStatus, () => Strings.SettingsSearch_BiosWmiReliability),
            ("gaming hub 游戏中心", "Status", "OMEN Gaming Hub detection", () => Strings.SettingsSearch_TabStatus, () => Strings.SettingsSearch_GamingHubDetection),
            ("startup 启动 开机", "General", "Start with Windows", () => Strings.SettingsSearch_TabGeneral, () => Strings.SettingsSearch_StartWithWindows),
            ("tray 托盘 最小化", "General", "Minimize to tray on close", () => Strings.SettingsSearch_TabGeneral, () => Strings.SettingsSearch_MinimizeToTray),
            ("language 语言", "General", "Interface language", () => Strings.SettingsSearch_TabGeneral, () => Strings.SettingsSearch_InterfaceLanguage),
            ("lite 精简 新手", "General", "Beginner-friendly UI mode that hides advanced tabs", () => Strings.SettingsSearch_TabGeneral, () => Strings.SettingsSearch_LiteMode),
            ("log 日志", "General", "Log verbosity and diagnostics", () => Strings.SettingsSearch_TabGeneral, () => Strings.SettingsSearch_LogSettings),
            ("thermal protection 过热保护", "Advanced", "Thermal protection and emergency max-fan thresholds", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_ThermalProtectionDesc),
            ("emergency 紧急", "Advanced", "Emergency max-fan threshold", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_EmergencyMaxFan),
            ("hysteresis 滞回", "Advanced", "Fan hysteresis", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_FanHysteresis),
            ("polling 轮询 间隔", "Advanced", "Monitoring cadence and low overhead mode", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_MonitoringCadence),
            ("power 电源 切换", "Advanced", "Auto-switch modes on AC / battery", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_AutoSwitchAcBattery),
            ("restore 恢复", "Advanced", "Restore last hardware settings on startup", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_RestoreOnStartup),
            ("update 更新", "Advanced", "Automatic update checks", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_AutoUpdateChecks),
            ("hotkey 热键 快捷键", "Advanced", "Global hotkeys", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_GlobalHotkeys),
            ("notification 通知", "Advanced", "Notifications and temperature warnings", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_NotificationsAndTempWarnings),
            ("cleaning 清灰 除尘", "Advanced", "Fan cleaning (dust expulsion)", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_FanCleaningDesc),
            ("ec reset 复位", "Advanced", "Reset EC to defaults", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_EcResetDefaults),
            ("bloatware 预装 卸载", "Advanced", "HP bloatware removal", () => Strings.SettingsSearch_TabAdvanced, () => Strings.SettingsSearch_BloatwareRemoval),
            ("theme 主题", "Appearance", "Accent theme", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_AccentTheme),
            ("osd 悬浮窗 覆盖层", "Appearance", "On-screen display overlay", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_OsdOverlay),
            ("battery 电池", "Appearance", "Battery care charge limit", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_BatteryCareLimit),
            ("profile 配置 导入 导出", "Appearance", "Import / export settings profile", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_ImportExportProfile),
            ("diagnostics 诊断", "Appearance", "Export diagnostics bundle", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_ExportDiagnostics),
            ("reset 重置", "Appearance", "Reset all settings to defaults", () => Strings.SettingsSearch_TabAppearance, () => Strings.SettingsSearch_ResetAllDefaults),
            ("schedule 计划 定时", "Scheduler", "Time-of-day automation rules", () => Strings.SettingsSearch_TabScheduler, () => Strings.SettingsSearch_ScheduleRules),
            ("automation 自动化", "Scheduler", "Battery, AC, temperature and idle automation rules", () => Strings.SettingsSearch_TabScheduler, () => Strings.SettingsSearch_AutomationRulesExtended),
        };

        private int _selectedSettingsTabIndex;
        public int SelectedSettingsTabIndex
        {
            get => _selectedSettingsTabIndex;
            set => SetProperty(ref _selectedSettingsTabIndex, value);
        }

        public ICommand OpenSearchResultCommand { get; }

        private void OpenSearchResult(object? parameter)
        {
            if (parameter is not SettingsSearchResult result) return;
            var index = Array.IndexOf(SettingsTabs, result.TabKey);
            if (index < 0) return;
            SelectedSettingsTabIndex = index;
            SettingsSearchQuery = string.Empty;
        }

        public IEnumerable<SettingsSearchResult> SettingsSearchResults
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_settingsSearchQuery))
                    return Enumerable.Empty<SettingsSearchResult>();
                var q = _settingsSearchQuery.Trim().ToLowerInvariant();
                // Match against the bilingual terms and the localized display text, plus the canonical
                // English tab/description so the search still finds an entry when the catalog text differs.
                return _searchCatalog
                    .Select(e => (e.Term, e.TabName, e.Description, Tab: e.TabLocal(), Desc: e.DescriptionLocal()))
                    .Where(e => e.Term.ToLowerInvariant().Contains(q)
                             || e.Desc.ToLowerInvariant().Contains(q)
                             || e.Tab.ToLowerInvariant().Contains(q)
                             || e.Description.ToLowerInvariant().Contains(q)
                             || e.TabName.ToLowerInvariant().Contains(q))
                    .Select(e => new SettingsSearchResult(e.Tab, e.Desc, e.TabName))
                    .Take(8);
            }
        }

        #endregion

        #region Scheduler

        public ObservableCollection<ScheduleRule> ScheduleRules { get; } = new();
        public ObservableCollection<AutomationRuleEditorItem> AutomationRules { get; } = new();

        private void AttachAutomationRule(AutomationRuleEditorItem item)
        {
            item.PropertyChanged += (_, _) => PersistAutomationRules();
        }

        private void PersistAutomationRules()
        {
            _config.AutomationRules = AutomationRules.Select(r => r.ToAutomationRule()).ToList();
            _configService.Save(_config);
        }

        private void EnforceScheduleRules(object? sender, EventArgs e)
        {
            var now = DateTime.Now;
            var currentMinute = now.ToString("HH:mm");
            if (currentMinute == _lastScheduleMinute) return;
            _lastScheduleMinute = currentMinute;

            foreach (var rule in ScheduleRules)
            {
                if (!rule.IsEnabled) continue;
                if (rule.TriggerTime != currentMinute) continue;
                if (rule.ActiveDays.Count > 0 && !rule.ActiveDays.Contains((int)now.DayOfWeek)) continue;

                _logging.Info($"[Scheduler] Firing rule '{rule.RuleName}' at {currentMinute}");
                // Fan preset and performance mode are stored; consuming VMs pick them up on next interaction.
                if (!string.IsNullOrWhiteSpace(rule.FanPreset))
                    _config.LastPerformanceModeName ??= rule.PerformanceMode; // placeholder — full wiring via event
                _configService.Save(_config);
            }
        }

        private void UpdateScheduleTimerState()
        {
            if (ScheduleRules.Count > 0)
            {
                StartScheduleTimer();
            }
            else
            {
                StopScheduleTimer();
                _lastScheduleMinute = null;
            }
        }

        private void StartScheduleTimer()
        {
            if (_scheduleTimer == null)
            {
                _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                _scheduleTimer.Tick += EnforceScheduleRules;
            }

            if (!_scheduleTimer.IsEnabled)
            {
                _scheduleTimer.Start();
                BackgroundTimerRegistry.Register(
                    ScheduleTimerRegistryName,
                    "SettingsViewModel",
                    "Enforces user-defined time-of-day profile schedule rules",
                    30000,
                    BackgroundTimerTier.Optional);
            }
        }

        private void StopScheduleTimer()
        {
            if (_scheduleTimer != null)
            {
                _scheduleTimer.Stop();
            }

            BackgroundTimerRegistry.Unregister(ScheduleTimerRegistryName);
        }

        #endregion
        
        #region Driver Status Properties
        
        public string DriverStatusText
        {
            get => _driverStatusText;
            set { _driverStatusText = value; OnPropertyChanged(); }
        }
        
        public string DriverStatusDetail
        {
            get => _driverStatusDetail;
            set { _driverStatusDetail = value; OnPropertyChanged(); }
        }
        
        public Brush DriverStatusColor
        {
            get => _driverStatusColor;
            set { _driverStatusColor = value; OnPropertyChanged(); }
        }
        
        #endregion
        
        #region System Status Properties (for Settings page)
        
        public string FanBackend
        {
            get => _fanBackend;
            set { _fanBackend = value; OnPropertyChanged(); }
        }
        
        public bool SecureBootEnabled
        {
            get => _secureBootEnabled;
            set { _secureBootEnabled = value; OnPropertyChanged(); }
        }
        
        public bool PawnIOAvailable
        {
            get => _pawnIOAvailable;
            set { _pawnIOAvailable = value; OnPropertyChanged(); }
        }
        
        public bool OghInstalled
        {
            get => _oghInstalled;
            set { _oghInstalled = value; OnPropertyChanged(); }
        }

        public string ResumeRecoveryStatus
        {
            get => _resumeRecoveryStatus;
            set { _resumeRecoveryStatus = value; OnPropertyChanged(); }
        }

        public string ResumeRecoverySummary
        {
            get => _resumeRecoverySummary;
            set { _resumeRecoverySummary = value; OnPropertyChanged(); }
        }

        public string ResumeRecoveryTimeline
        {
            get => _resumeRecoveryTimeline;
            set { _resumeRecoveryTimeline = value; OnPropertyChanged(); }
        }

        public string ResumeRecoveryLastUpdated
        {
            get => _resumeRecoveryLastUpdated;
            set { _resumeRecoveryLastUpdated = value; OnPropertyChanged(); }
        }

        public string ModelIdentitySummary
        {
            get => _modelIdentitySummary;
            set { _modelIdentitySummary = value; OnPropertyChanged(); }
        }

        public string ModelIdentityResolvedModel
        {
            get => _modelIdentityResolvedModel;
            set { _modelIdentityResolvedModel = value; OnPropertyChanged(); }
        }

        public string ModelIdentityResolutionSource
        {
            get => _modelIdentityResolutionSource;
            set { _modelIdentityResolutionSource = value; OnPropertyChanged(); }
        }

        public string ModelIdentityConfidence
        {
            get => _modelIdentityConfidence;
            set { _modelIdentityConfidence = value; OnPropertyChanged(); }
        }

        public string ModelIdentityBadgeText
        {
            get => _modelIdentityBadgeText;
            set { _modelIdentityBadgeText = value; OnPropertyChanged(); }
        }

        public string ModelIdentityBadgeTone
        {
            get => _modelIdentityBadgeTone;
            set { _modelIdentityBadgeTone = value; OnPropertyChanged(); }
        }

        public string ModelIdentityWarningText
        {
            get => _modelIdentityWarningText;
            set { _modelIdentityWarningText = value; OnPropertyChanged(); }
        }

        public bool ModelIdentityHasWarning
        {
            get => _modelIdentityHasWarning;
            set { _modelIdentityHasWarning = value; OnPropertyChanged(); }
        }

        public string ModelIdentityKeyboardModel
        {
            get => _modelIdentityKeyboardModel;
            set { _modelIdentityKeyboardModel = value; OnPropertyChanged(); }
        }

        public string ModelIdentityKeyboardSource
        {
            get => _modelIdentityKeyboardSource;
            set { _modelIdentityKeyboardSource = value; OnPropertyChanged(); }
        }

        public string ModelIdentityKeyboardConfidence
        {
            get => _modelIdentityKeyboardConfidence;
            set { _modelIdentityKeyboardConfidence = value; OnPropertyChanged(); }
        }

        public string ModelIdentityRawSummary
        {
            get => _modelIdentityRawSummary;
            set { _modelIdentityRawSummary = value; OnPropertyChanged(); }
        }

        public string ModelIdentityCopySummary
        {
            get => _modelIdentityCopySummary;
            set
            {
                _modelIdentityCopySummary = value;
                OnPropertyChanged();
            }
        }
        
        private string _oghDetectionDetail = "";
        public string OghDetectionDetail
        {
            get => _oghDetectionDetail;
            set { _oghDetectionDetail = value; OnPropertyChanged(); }
        }
        
        // Standalone status properties (v2.7.0)
        private string _standaloneStatus = "Checking...";
        private string _standaloneStatusColor = "Gray";
        private string _standaloneStatusSummary = "";
        private DependencyAudit? _dependencyAudit;
        
        public string StandaloneStatus
        {
            get => _standaloneStatus;
            set { _standaloneStatus = value; OnPropertyChanged(); }
        }
        
        public string StandaloneStatusColor
        {
            get => _standaloneStatusColor;
            set { _standaloneStatusColor = value; OnPropertyChanged(); }
        }
        
        public string StandaloneStatusSummary
        {
            get => _standaloneStatusSummary;
            set { _standaloneStatusSummary = value; OnPropertyChanged(); }
        }
        
        public DependencyAudit? DependencyAudit
        {
            get => _dependencyAudit;
            set { _dependencyAudit = value; OnPropertyChanged(); }
        }
        
        /// <summary>
        /// Refresh the standalone dependency audit.
        /// </summary>
        public void RefreshStandaloneStatus()
        {
            try
            {
                _systemInfoService.ClearAuditCache();
                var audit = _systemInfoService.PerformDependencyAudit();
                DependencyAudit = audit;
                StandaloneStatus = audit.StatusText switch
                {
                    "Degraded" => Strings.SettingsViewModel_StatusDegraded,
                    "Healthy" => Strings.SettingsViewModel_StatusHealthy,
                    "Standalone" => Strings.Settings_StandaloneStatusStandalone,
                    "Limited" => Strings.Settings_StandaloneStatusLimited,
                    "Critical" => Strings.Settings_StandaloneStatusCritical,
                    _ => audit.StatusText
                };
                StandaloneStatusColor = audit.StatusColor;
                StandaloneStatusSummary = audit.Summary switch
                {
                    var s when s.StartsWith("Optional degradation: fully standalone, but ") && s.EndsWith(" optional component(s) unavailable (OGH and HP-SEU are not required for core operation)") =>
                        string.Format(Strings.SettingsViewModel_StandaloneOptionalDegradation,
                            s.Substring("Optional degradation: fully standalone, but ".Length, s.Length - "Optional degradation: fully standalone, but ".Length - " optional component(s) unavailable (OGH and HP-SEU are not required for core operation)".Length)),
                    "OmenCore is running fully standalone without HP dependencies" => Strings.SettingsViewModel_StandaloneFully,
                    "Critical degradation: direct HP WMI BIOS interface is unavailable; fallback backend is active (core fan control works, some HP-dependent features may be limited)" => Strings.Settings_StandaloneDirectWmiUnavailable,
                    var s when s.StartsWith("Critical degradation: missing ") && s.Contains(" required component(s): ") =>
                        string.Format(Strings.Settings_StandaloneCriticalMissingFormat,
                            s.Substring("Critical degradation: missing ".Length, s.IndexOf(" required component(s): ", StringComparison.Ordinal) - "Critical degradation: missing ".Length),
                            s.Substring(s.IndexOf(" required component(s): ", StringComparison.Ordinal) + " required component(s): ".Length)),
                    _ => audit.Summary
                };
            }
            catch (Exception ex)
            {
                _logging.Error($"Failed to perform dependency audit: {ex.Message}", ex);
                StandaloneStatus = Strings.SettingsViewModel_StatusError;
                StandaloneStatusColor = "#FF6B6B";
                StandaloneStatusSummary = string.Format(Strings.SettingsViewModel_AuditFailed, ex.Message);
            }
        }

        public void RefreshResumeRecoveryStatus()
        {
            if (_resumeRecoveryDiagnostics == null)
            {
                return;
            }

            var statusMap = new System.Collections.Generic.Dictionary<string, string>
            {
                ["No recent resume activity"] = Strings.SettingsViewModel_NoRecentResumeActivity,
                ["No recent resume event"] = Strings.SettingsViewModel_NoRecentResumeEvent,
                ["Suspended"] = Strings.Settings_ResumeStatusSuspended,
                ["Recovering"] = Strings.Settings_ResumeStatusRecovering,
                ["Healthy"] = Strings.Settings_ResumeStatusHealthy,
                ["Attention Needed"] = Strings.Settings_ResumeStatusAttentionNeeded
            };
            ResumeRecoveryStatus = statusMap.TryGetValue(_resumeRecoveryDiagnostics.Status, out var st) ? st : _resumeRecoveryDiagnostics.Status;
            ResumeRecoverySummary = _resumeRecoveryDiagnostics.Summary switch
            {
                "No suspend/resume recovery timeline recorded yet." => Strings.SettingsViewModel_NoTimelineSummary,
                "System suspend detected. Waiting for resume recovery to begin." => Strings.Settings_ResumeSummarySuspended,
                "Resume detected. Recovery timeline is being collected." => Strings.Settings_ResumeSummaryRecovering,
                var s => s
            };
            var entries = _resumeRecoveryDiagnostics.SnapshotEntries();
            ResumeRecoveryTimeline = entries.Count == 0
                ? Strings.SettingsViewModel_NoTimelineRecorded
                : string.Join(Environment.NewLine, entries.Select(e => string.Format(
                    Strings.Resume_TimelineLineFormat,
                    e.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                    LocalizeResumeSource(e.Source),
                    LocalizeResumeMessage(e.Message))));
            var lastUpdated = _resumeRecoveryDiagnostics.LastUpdatedText;
            if (lastUpdated.StartsWith("Last update: ", StringComparison.Ordinal))
            {
                ResumeRecoveryLastUpdated = string.Format(Strings.Resume_LastUpdatedFormat, lastUpdated.Substring("Last update: ".Length));
            }
            else
            {
                ResumeRecoveryLastUpdated = statusMap.TryGetValue(lastUpdated, out var lu) ? lu : lastUpdated;
            }
        }

        private static string LocalizeResumeSource(string source) => source switch
        {
            "power" => Strings.Resume_SourcePower,
            "monitoring" => Strings.Resume_SourceMonitoring,
            "watchdog" => Strings.Resume_SourceWatchdog,
            "self-check" => Strings.Resume_SourceSelfCheck,
            "fan" => Strings.Resume_SourceFan,
            _ => source
        };

        private static string LocalizeResumeMessage(string message)
        {
            if (message == "Suspend detected") return Strings.Resume_MsgSuspendDetected;
            if (message == "Resume detected") return Strings.Resume_MsgResumeDetected;
            if (message == "Monitoring paused for suspend") return Strings.Resume_MsgMonitoringPaused;
            if (message == "Monitoring resumed after standby") return Strings.Resume_MsgMonitoringResumed;
            if (message == "Bridge refresh succeeded after resume") return Strings.Resume_MsgBridgeSucceeded;
            if (message == "Bridge refresh after resume reported incomplete recovery") return Strings.Resume_MsgBridgeIncomplete;
            if (message.StartsWith("Bridge refresh after resume failed: ", StringComparison.Ordinal))
                return string.Format(Strings.Resume_MsgBridgeFailedFormat, message.Substring("Bridge refresh after resume failed: ".Length));
            if (message == "Freeze detection suspended for sleep") return Strings.Resume_MsgFreezeSuspended;
            if (message == "Resume grace window ended") return Strings.Resume_MsgGraceEnded;
            if (message == "All services recovered successfully.") return Strings.Resume_MsgAllRecovered;
            if (message.StartsWith("Resume grace window started (", StringComparison.Ordinal) && message.EndsWith("s)", StringComparison.Ordinal))
                return string.Format(Strings.Resume_MsgGraceStartedFormat, message.Substring("Resume grace window started (".Length, message.Length - "Resume grace window started (".Length - 2));
            return message;
        }

        public void RefreshModelIdentityStatus()
        {
            try
            {
                var systemInfo = _systemInfoService.GetSystemInfo();
                var summary = ModelIdentityResolutionService.Build(systemInfo, _detectedCapabilities, _logging);

                ModelIdentitySummary = ModelIdentityDisplay.BuildDisplaySummary(summary);
                ModelIdentityResolvedModel = ModelIdentityDisplay.LocalizeResolvedModel(summary.ResolvedModel, summary.CapabilityProductId);
                ModelIdentityResolutionSource = ModelIdentityDisplay.LocalizeSource(summary.ResolutionSource);
                ModelIdentityConfidence = ModelIdentityDisplay.LocalizeConfidence(summary.Confidence);
                ModelIdentityBadgeText = summary.BadgeText switch
                {
                    "Unknown" => Strings.SettingsViewModel_BadgeUnknown,
                    "Exact match" => Strings.SettingsViewModel_BadgeExactMatch,
                    "Unverified profile" => Strings.SettingsViewModel_BadgeUnverified,
                    "Inferred match" => Strings.SettingsViewModel_BadgeInferred,
                    "Family fallback" => Strings.SettingsViewModel_BadgeFamilyFallback,
                    "Default fallback" => Strings.SettingsViewModel_BadgeDefaultFallback,
                    "Fallback" => Strings.SettingsViewModel_BadgeFallback,
                    _ => summary.BadgeText
                };
                ModelIdentityBadgeTone = summary.BadgeTone;
                ModelIdentityKeyboardModel = ModelIdentityDisplay.LocalizeModelName(summary.KeyboardModel);
                ModelIdentityKeyboardSource = ModelIdentityDisplay.LocalizeSource(summary.KeyboardResolutionSource);
                ModelIdentityKeyboardConfidence = ModelIdentityDisplay.LocalizeConfidence(summary.KeyboardConfidence);
                ModelIdentityRawSummary = ModelIdentityDisplay.BuildDisplayRawIdentity(summary);
                ModelIdentityCopySummary = summary.ClipboardSummary;

                var capabilityWarning = ModelIdentityDisplay.LocalizeCapabilityWarning(summary.WarningText);
                var keyboardWarning = ModelIdentityDisplay.LocalizeKeyboardWarning(summary.KeyboardWarningText);
                var warningParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(capabilityWarning))
                {
                    warningParts.Add(capabilityWarning);
                }
                if (!string.IsNullOrWhiteSpace(keyboardWarning))
                {
                    warningParts.Add(keyboardWarning);
                }

                ModelIdentityWarningText = string.Join(Environment.NewLine, warningParts);
                ModelIdentityHasWarning = warningParts.Count > 0;
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to build model identity summary: {ex.Message}");
                ModelIdentitySummary = Strings.SettingsViewModel_IdentityAnalysisFailed;
                ModelIdentityResolvedModel = Strings.SettingsViewModel_ValueUnknown;
                ModelIdentityResolutionSource = Strings.SettingsViewModel_ValueUnavailable;
                ModelIdentityConfidence = Strings.SettingsViewModel_ValueUnknown;
                ModelIdentityBadgeText = Strings.Settings_ModelIdentityUnavailable;
                ModelIdentityBadgeTone = "error";
                ModelIdentityKeyboardModel = Strings.SettingsViewModel_ValueUnknown;
                ModelIdentityKeyboardSource = Strings.Settings_ModelIdentityUnavailable;
                ModelIdentityKeyboardConfidence = Strings.SettingsViewModel_ValueUnknown;
                ModelIdentityWarningText = ex.Message;
                ModelIdentityHasWarning = true;
                ModelIdentityRawSummary = string.Empty;
                ModelIdentityCopySummary = string.Empty;
            }
        }

        private void CopyModelIdentitySummary()
        {
            if (string.IsNullOrWhiteSpace(ModelIdentityCopySummary))
            {
                return;
            }

            try
            {
                Clipboard.SetText(ModelIdentityCopySummary);
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to copy model identity summary: {ex.Message}");
            }
        }
        
        // PawnIO-Only Mode (v2.7.0)
        private bool _pawnIOOnlyMode;
        
        /// <summary>
        /// Force PawnIO-only backend mode. Disables HP service-dependent features.
        /// </summary>
        public bool PawnIOOnlyMode
        {
            get => _pawnIOOnlyMode;
            set 
            { 
                if (_pawnIOOnlyMode != value)
                {
                    _pawnIOOnlyMode = value; 
                    OnPropertyChanged();
                    
                    // Persist to config
                    if (_config?.Features != null)
                    {
                        _config.Features.PawnIOOnlyMode = value;
                        _configService.Save(_config);
                        _logging.Info($"PawnIO-Only Mode: {(value ? "Enabled" : "Disabled")}");
                    }
                }
            }
        }
        
        // BIOS Reliability Stats (v2.7.0)
        private Hardware.BiosReliabilityStats? _biosReliabilityStats;
        
        /// <summary>
        /// BIOS WMI query reliability statistics.
        /// </summary>
        public Hardware.BiosReliabilityStats? BiosReliabilityStats
        {
            get => _biosReliabilityStats;
            private set { _biosReliabilityStats = value; OnPropertyChanged(); OnPropertyChanged(nameof(BiosReliabilityText)); OnPropertyChanged(nameof(BiosReliabilityColor)); }
        }
        
        /// <summary>
        /// Summary text for BIOS reliability.
        /// </summary>
        public string BiosReliabilityText => _biosReliabilityStats is { } stats
            ? string.Format(Strings.Settings_BiosReliabilitySummaryFormat, stats.Successes, stats.TotalAttempts,
                stats.SuccessRate.ToString("F1"), LocalizeBiosRating(stats.HealthRating))
            : Strings.Common_NotAvailable;

        private static string LocalizeBiosRating(string rating) => rating switch
        {
            "Excellent" => Strings.Settings_BiosRatingExcellent,
            "Good" => Strings.Settings_BiosRatingGood,
            "Fair" => Strings.Settings_BiosRatingFair,
            "Poor" => Strings.Settings_BiosRatingPoor,
            "Critical" => Strings.Settings_BiosRatingCritical,
            _ => rating
        };
        
        /// <summary>
        /// Color for BIOS reliability indicator.
        /// </summary>
        public string BiosReliabilityColor => _biosReliabilityStats?.HealthRating switch
        {
            "Excellent" => "#4CAF50",
            "Good" => "#8BC34A",
            "Fair" => "#FFC107",
            "Poor" => "#FF9800",
            "Critical" => "#F44336",
            _ => "#9E9E9E"
        };
        
        /// <summary>
        /// Refresh BIOS reliability statistics.
        /// </summary>
        public void RefreshBiosReliability()
        {
            if (_wmiBios != null && _wmiBios.IsAvailable)
            {
                BiosReliabilityStats = _wmiBios.GetReliabilityStats();
            }
        }
        
        #endregion
        
        #region BIOS Update Properties
        
        public string SystemModel
        {
            get => _systemModel;
            set { _systemModel = value; OnPropertyChanged(); }
        }
        
        public string CurrentBiosVersion
        {
            get => _currentBiosVersion;
            set { _currentBiosVersion = value; OnPropertyChanged(); }
        }
        
        public string LatestBiosVersion
        {
            get => _latestBiosVersion;
            set { _latestBiosVersion = value; OnPropertyChanged(); }
        }
        
        public bool BiosUpdateAvailable
        {
            get => _biosUpdateAvailable;
            set 
            { 
                _biosUpdateAvailable = value; 
                OnPropertyChanged();
                (DownloadBiosUpdateCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
        
        public string BiosDownloadUrl
        {
            get => _biosDownloadUrl;
            set 
            { 
                _biosDownloadUrl = value; 
                OnPropertyChanged();
                (DownloadBiosUpdateCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
        
        public string BiosCheckStatus
        {
            get => _biosCheckStatus;
            set { _biosCheckStatus = value; OnPropertyChanged(); }
        }
        
        public bool IsBiosCheckInProgress
        {
            get => _isBiosCheckInProgress;
            set 
            { 
                _isBiosCheckInProgress = value; 
                OnPropertyChanged();
                (CheckBiosUpdatesCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
        
        public Brush BiosStatusColor
        {
            get => _biosStatusColor;
            set { _biosStatusColor = value; OnPropertyChanged(); }
        }
        
        #endregion

        #region Private Methods

        private void LoadSettings()
        {
            // Load from config
            _historyCount = _config.Monitoring.HistoryCount;
            _lowOverheadMode = _config.Monitoring.LowOverheadMode;
            _autoCheckUpdates = _config.Updates?.AutoCheckEnabled ?? true;
            _includePreReleases = _config.Updates?.IncludePreReleases ?? false;
            // Map CheckIntervalHours to dropdown index: 0=Every startup, 1=Every 6 hours, 2=Daily(12h), 3=Weekly
            _updateCheckIntervalIndex = _config.Updates?.CheckIntervalHours switch
            {
                0 => 0,      // Every startup
                6 => 1,      // Every 6 hours
                12 => 2,     // Daily
                168 => 3,    // Weekly
                _ => 2       // Default to daily
            };
            
            // Load hotkey and notification settings
            _hotkeysEnabled = _config.Monitoring.HotkeysEnabled;
            _hotkeysWindowFocused = _config.Monitoring.WindowFocusedHotkeys;
            _notificationsEnabled = _config.Monitoring.NotificationsEnabled;
            _gameNotificationsEnabled = _config.Monitoring.GameNotificationsEnabled;
            _modeChangeNotificationsEnabled = _config.Monitoring.ModeChangeNotificationsEnabled;
            _temperatureWarningsEnabled = _config.Monitoring.TemperatureWarningsEnabled;
            
            // Load UI preferences
            _startMinimized = _config.Monitoring.StartMinimized;
            _minimizeToTrayOnClose = _config.Monitoring.MinimizeToTrayOnClose;
            _stayOnTop = _config.StayOnTop;
            _headlessMode = _config.HeadlessMode;
            _liteModeEnabled = _config.LiteModeEnabled;
            _linkFanToPerformanceMode = _config.LinkFanToPerformanceMode;
            _enableStartupHardwareRestore = _config.EnableStartupHardwareRestore;
            _startupRestoreFansEnabled = StartupRestorePolicy.IsEnabled(_config, StartupRestoreCategory.Fans);
            _restoreMaxFanOnStartup = _config.RestoreMaxFanOnStartup;
            _startupRestorePerformanceEnabled = StartupRestorePolicy.IsEnabled(_config, StartupRestoreCategory.Performance);
            _startupRestoreRgbEnabled = StartupRestorePolicy.IsEnabled(_config, StartupRestoreCategory.Rgb);
            _startupRestoreTuningEnabled = StartupRestorePolicy.IsEnabled(_config, StartupRestoreCategory.Tuning);
            _allowStartupRestoreOnOmen16OrVictus = _config.AllowStartupRestoreOnOmen16OrVictus;
            _useSoftwareRendering = _config.UseSoftwareRendering;
            _reduceMotion = _config.ReduceMotion;
            _language = OmenCore.Localization.Language.Normalize(_config.Language);
            _uiScalePercent = OmenCore.Utils.UiScale.Normalize(_config.UiScalePercent);
            
            // Load power automation settings
            _powerAutomationEnabled = _config.PowerAutomation?.Enabled ?? false;
            _acFanPreset = _config.PowerAutomation?.AcFanPreset ?? "Auto";
            _acPerformanceMode = _config.PowerAutomation?.AcPerformanceMode ?? "Balanced";
            _batteryFanPreset = _config.PowerAutomation?.BatteryFanPreset ?? "Quiet";
            _batteryPerformanceMode = _config.PowerAutomation?.BatteryPerformanceMode ?? "Silent";

            // Load hardware worker settings
            _hardwareWorkerOrphanTimeoutEnabled = _config.HardwareWorkerOrphanTimeoutEnabled;
            _hardwareWorkerOrphanTimeoutMinutes = _config.HardwareWorkerOrphanTimeoutMinutes;

            // Check startup status - first check Task Scheduler, then fall back to registry
            _startWithWindows = CheckStartupTaskExists() || CheckStartupRegistryExists();
            
            // Load PawnIO-Only Mode (v2.7.0)
            _pawnIOOnlyMode = _config.Features?.PawnIOOnlyMode ?? false;
            
            _logging.Info($"Settings loaded: Hotkeys={_hotkeysEnabled}, Notifications={_notificationsEnabled}, PowerAutomation={_powerAutomationEnabled}, PawnIOOnly={_pawnIOOnlyMode}");
        }

        private void SaveSettings()
        {
            // Preserve compatibility values for older configs/tools even though runtime cadence
            // is now owned entirely by the unified active/idle/tray/overlay policy.
            _config.Monitoring.PollingProfile = _lowOverheadMode ? "Low overhead" : "Balanced";
            _config.Monitoring.PollIntervalMs = _lowOverheadMode ? 2000 : 1000;
            _config.Monitoring.HistoryCount = _historyCount;
            _config.Monitoring.LowOverheadMode = _lowOverheadMode;
            
            // Save hotkey and notification settings
            _config.Monitoring.HotkeysEnabled = _hotkeysEnabled;
            _config.Monitoring.WindowFocusedHotkeys = _hotkeysWindowFocused;
            _config.Monitoring.NotificationsEnabled = _notificationsEnabled;
            _config.Monitoring.GameNotificationsEnabled = _gameNotificationsEnabled;
            _config.Monitoring.ModeChangeNotificationsEnabled = _modeChangeNotificationsEnabled;
            _config.Monitoring.TemperatureWarningsEnabled = _temperatureWarningsEnabled;
            
            // Save UI preferences
            _config.Monitoring.StartMinimized = _startMinimized;
            _config.Monitoring.MinimizeToTrayOnClose = _minimizeToTrayOnClose;
            _config.StayOnTop = _stayOnTop;
            _config.HeadlessMode = _headlessMode;
            _config.LiteModeEnabled = _liteModeEnabled;
            _config.LinkFanToPerformanceMode = _linkFanToPerformanceMode;
            _config.EnableStartupHardwareRestore = _enableStartupHardwareRestore;
            _config.StartupRestoreFansEnabled = _startupRestoreFansEnabled;
            _config.RestoreMaxFanOnStartup = _restoreMaxFanOnStartup;
            _config.StartupRestorePerformanceEnabled = _startupRestorePerformanceEnabled;
            _config.StartupRestoreRgbEnabled = _startupRestoreRgbEnabled;
            _config.StartupRestoreTuningEnabled = _startupRestoreTuningEnabled;
            _config.AllowStartupRestoreOnOmen16OrVictus = _allowStartupRestoreOnOmen16OrVictus;
            _config.UseSoftwareRendering = _useSoftwareRendering;
            _config.ReduceMotion = _reduceMotion;
            _config.Language = _language;
            _config.UiScalePercent = _uiScalePercent;
            
            // Save power automation settings
            _config.PowerAutomation ??= new PowerAutomationSettings();
            _config.PowerAutomation.Enabled = _powerAutomationEnabled;
            _config.PowerAutomation.AcFanPreset = _acFanPreset;
            _config.PowerAutomation.AcPerformanceMode = _acPerformanceMode;
            _config.PowerAutomation.BatteryFanPreset = _batteryFanPreset;
            _config.PowerAutomation.BatteryPerformanceMode = _batteryPerformanceMode;
            
            // Save hardware worker settings
            _config.HardwareWorkerOrphanTimeoutEnabled = _hardwareWorkerOrphanTimeoutEnabled;
            _config.HardwareWorkerOrphanTimeoutMinutes = _hardwareWorkerOrphanTimeoutMinutes;
            
            if (_config.Updates == null)
                _config.Updates = new UpdatePreferences();
            _config.Updates.AutoCheckEnabled = _autoCheckUpdates;
            _config.Updates.IncludePreReleases = _includePreReleases;
            // Map dropdown index to hours: 0=Every startup(0), 1=Every 6 hours(6), 2=Daily(12), 3=Weekly(168)
            _config.Updates.CheckIntervalHours = _updateCheckIntervalIndex switch
            {
                0 => 0,      // Every startup
                1 => 6,      // Every 6 hours  
                2 => 12,     // Daily
                3 => 168,    // Weekly
                _ => 12      // Default to daily
            };

            _configService.Save(_config);
        }

        /// <summary>
        /// Check if OmenCore scheduled task exists for startup.
        /// </summary>
        private bool CheckStartupTaskExists()
        {
            try
            {
                var currentExePath = Process.GetCurrentProcess().MainModule?.FileName;
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "schtasks",
                        Arguments = "/query /tn \"OmenCore\" /xml",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                };
                process.Start();

                // Read first, then wait: ReadToEnd() before WaitForExit() meant a wedged schtasks
                // held the settings page with no deadline ever applied.
                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                if (!ProcessWait.TryWait(process, 3000))
                {
                    _logging.Warn("Task Scheduler query timed out after 3s");
                    return false;
                }

                var output = ProcessWait.Complete(outputTask);
                ProcessWait.Complete(errorTask);
                
                var taskExists = process.ExitCode == 0 && IsStartupTaskXmlValid(output, currentExePath);
                if (taskExists)
                {
                    _logging.Info("Startup task 'OmenCore' found and validated in Task Scheduler");
                }
                else if (process.ExitCode == 0)
                {
                    _logging.Warn("Startup task 'OmenCore' exists but is disabled or points to an invalid command. Re-enable Start with Windows to recreate it.");
                }
                return taskExists;
            }
            catch (Exception ex)
            {
                _logging.Warn($"Could not check Task Scheduler for startup task: {ex.Message}");
                return false;
            }
        }

        private static bool IsStartupTaskXmlValid(string xml, string? expectedExePath)
        {
            if (string.IsNullOrWhiteSpace(xml))
                return false;

            try
            {
                var document = XDocument.Parse(xml);
                var ns = document.Root?.Name.Namespace ?? XNamespace.None;
                var enabledText = document.Root?
                    .Element(ns + "Settings")?
                    .Element(ns + "Enabled")?
                    .Value;
                var isEnabled = !string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase);

                var command = document.Root?
                    .Element(ns + "Actions")?
                    .Element(ns + "Exec")?
                    .Element(ns + "Command")?
                    .Value?
                    .Trim();

                if (!isEnabled || string.IsNullOrWhiteSpace(command))
                    return false;

                // A quoted XML Command is treated by Task Scheduler as the executable path
                // including quote characters, which leaves a task that exists but will not launch.
                if (command.StartsWith("\"", StringComparison.Ordinal) || command.EndsWith("\"", StringComparison.Ordinal))
                    return false;

                return string.IsNullOrWhiteSpace(expectedExePath) ||
                    string.Equals(
                        Path.GetFullPath(command),
                        Path.GetFullPath(expectedExePath),
                        StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        
        /// <summary>
        /// Check if OmenCore registry entry exists for startup (fallback method).
        /// </summary>
        [SupportedOSPlatform("windows")]
        private bool CheckStartupRegistryExists()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false);
                var exists = key?.GetValue("OmenCore") != null;
                if (exists)
                {
                    _logging.Info("Startup registry entry 'OmenCore' found");
                }
                return exists;
            }
            catch
            {
                return false;
            }
        }

        private void SetStartWithWindows(bool enable)
        {
            try
            {
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exePath)) return;
                
                // Use Task Scheduler for elevated startup (required for hardware access)
                // Don't use registry Run key - it causes double startup with installer shortcut
                var taskName = "OmenCore";
                
                // Always clean up old startup methods first to avoid duplicates
                CleanupOldStartupMethods(exePath);
                
                if (enable)
                {
                    // First, try to remove any existing task
                    try
                    {
                        using var deleteProcess = new Process
                        {
                            StartInfo = new ProcessStartInfo
                            {
                                FileName = "schtasks",
                                Arguments = $"/delete /tn \"{taskName}\" /f",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true
                            }
                        };
                        deleteProcess.Start();
                        deleteProcess.WaitForExit(3000);
                    }
                    catch { /* Task may not exist, ignore */ }
                    
                    // Create scheduled task via XML for reliable auto-start
                    // Uses LogonTrigger with StartWhenAvailable=true to handle:
                    //   - Normal restart (logon event fires)
                    //   - Fast Startup shutdown+start (StartWhenAvailable recovers missed trigger)
                    var xmlContent = BuildStartupTaskXml(exePath);
                    
                    // Write XML to temp file and import via schtasks
                    var xmlPath = Path.Combine(Path.GetTempPath(), "OmenCore_Task.xml");
                    File.WriteAllText(xmlPath, xmlContent, System.Text.Encoding.Unicode);
                    
                    using var createProcess = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = "schtasks",
                            Arguments = $"/create /tn \"{taskName}\" /xml \"{xmlPath}\" /f",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        }
                    };
                    createProcess.Start();
                    var outputTask = createProcess.StandardOutput.ReadToEndAsync();
                    var errorTask = createProcess.StandardError.ReadToEndAsync();
                    var exited = ProcessWait.TryWait(createProcess, 5000);
                    var output = ProcessWait.Complete(outputTask);
                    var error = ProcessWait.Complete(errorTask);
                    
                    // Clean up temp file
                    try { File.Delete(xmlPath); }
                    catch (Exception ex)
                    {
                        _logging.Debug($"Failed to delete temporary scheduled task XML '{xmlPath}': {ex.Message}");
                    }
                    
                    if (exited && createProcess.ExitCode == 0)
                    {
                        _logging.Info($"Created scheduled task '{taskName}' for elevated startup");
                        // NOTE: Don't add registry fallback - it causes double startup issues
                        
                        // Verify the task was created successfully
                        if (CheckStartupTaskExists())
                        {
                            _logging.Info("✓ Startup task verified in Task Scheduler");
                        }
                    }
                    else
                    {
                        _logging.Warn(exited
                            ? $"Task Scheduler creation returned exit code {createProcess.ExitCode}: {error}"
                            : "Task Scheduler creation timed out after 5s");
                        
                        // If task creation failed, it's likely because we're not elevated
                        // Try to show a helpful message
                        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                        var isElevated = new System.Security.Principal.WindowsPrincipal(identity)
                            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                        
                        if (!isElevated)
                        {
                            _logging.Warn("OmenCore is not running as administrator. To enable auto-start, please:");
                            _logging.Warn("1. Right-click OmenCore and 'Run as administrator'");
                            _logging.Warn("2. Enable 'Start with Windows' again");
                            _logging.Warn("Alternatively, use the installer with the 'Start with Windows' option checked.");
                            
                            // Reset the checkbox since creation failed
                            _startWithWindows = false;
                            OnPropertyChanged(nameof(StartWithWindows));
                            
                            System.Windows.MessageBox.Show(
                                Strings.Settings_AutoStartAdminBody,
                                Strings.Settings_AutoStartAdminTitle,
                                System.Windows.MessageBoxButton.OK,
                                System.Windows.MessageBoxImage.Warning);
                        }
                        else
                        {
                            _logging.Warn("Auto-start task creation failed despite being elevated. Check Windows Event Log for details.");
                        }
                    }
                }
                else
                {
                    // Remove scheduled task
                    try
                    {
                        using var deleteProcess = new Process
                        {
                            StartInfo = new ProcessStartInfo
                            {
                                FileName = "schtasks",
                                Arguments = $"/delete /tn \"{taskName}\" /f",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true
                            }
                        };
                        deleteProcess.Start();
                        deleteProcess.WaitForExit(3000);
                        _logging.Info($"Removed scheduled task '{taskName}'");
                    }
                    catch (Exception taskEx)
                    {
                        _logging.Warn($"Could not remove scheduled task: {taskEx.Message}");
                    }
                    
                    _logging.Info("Removed OmenCore from Windows startup");
                }
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "SetStartWithWindows",
                    message: "Failed to modify startup settings",
                    ex: ex);
            }
        }

        private static string BuildStartupTaskXml(string exePath)
        {
            var escapedExePath = System.Security.SecurityElement.Escape(exePath) ?? exePath;
            var workingDirectory = Path.GetDirectoryName(exePath);
            var escapedWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? null
                : System.Security.SecurityElement.Escape(workingDirectory);

            var workingDirectoryElement = string.IsNullOrWhiteSpace(escapedWorkingDirectory)
                ? string.Empty
                : $@"
      <WorkingDirectory>{escapedWorkingDirectory}</WorkingDirectory>";

            return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Start OmenCore with Windows (elevated)</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT5S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedExePath}</Command>
      <Arguments>--minimized</Arguments>{workingDirectoryElement}
    </Exec>
  </Actions>
</Task>";
        }
        
        /// <summary>
        /// Remove old startup methods that may cause duplicate launches.
        /// </summary>
        private void CleanupOldStartupMethods(string exePath)
        {
            try
            {
                // Remove registry Run entry if it exists (old method)
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
                key?.DeleteValue("OmenCore", false);
                
                // Remove startup folder shortcut if it exists (installer method)
                var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                var shortcutPath = Path.Combine(startupFolder, "OmenCore.lnk");
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                    _logging.Info("Removed old startup folder shortcut");
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"Could not clean up old startup methods: {ex.Message}");
            }
        }

        private void OpenConfigFolder()
        {
            try
            {
                var path = ConfigFolderPath;
                if (!Directory.Exists(path))
                    Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "OpenConfigFolder",
                    message: "Failed to open config folder",
                    ex: ex);
            }
        }

        private void OpenLogFolder()
        {
            try
            {
                var path = LogFolderPath;
                if (!Directory.Exists(path))
                    Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "OpenLogFolder",
                    message: "Failed to open log folder",
                    ex: ex);
            }
        }

        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "OpenUrl",
                    message: $"Failed to open URL: {url}",
                    ex: ex);
            }
        }

        private void CheckFanCleaningAvailability()
        {
            var systemInfo = _systemInfoService.GetSystemInfo();
            
            if (systemInfo.IsHpGaming)
            {
                var canClean = _fanCleaningService.IsSupported;
                if (canClean)
                {
                    FanCleaningStatusText = string.Format(Strings.FanCleaning_DetectedFormat, systemInfo.Model);
                    FanCleaningStatusIcon = "M21,7L9,19L3.5,13.5L4.91,12.09L9,16.17L19.59,5.59L21,7Z"; // Checkmark
                    FanCleaningStatusColor = new SolidColorBrush(Color.FromRgb(129, 199, 132)); // Green
                    CanStartFanCleaning = true;
                }
                else
                {
                    var reason = _fanCleaningService.UnsupportedReason;
                    FanCleaningStatusText = string.Format(Strings.FanCleaning_ReasonFormat, reason);
                    FanCleaningStatusIcon = "M13,14H11V10H13M13,18H11V16H13M1,21H23L12,2L1,21Z"; // Warning
                    FanCleaningStatusColor = new SolidColorBrush(Color.FromRgb(255, 183, 77)); // Orange
                    CanStartFanCleaning = false;
                    _logging.Info($"Fan cleaning unavailable: {reason}");
                }
            }
            else
            {
                FanCleaningStatusText = string.Format(Strings.SettingsViewModel_FanCleaningNonHp, systemInfo.Manufacturer, systemInfo.Model);
                FanCleaningStatusIcon = "M19,6.41L17.59,5L12,10.59L6.41,5L5,6.41L10.59,12L5,17.59L6.41,19L12,13.41L17.59,19L19,17.59L13.41,12L19,6.41Z"; // X
                FanCleaningStatusColor = new SolidColorBrush(Color.FromRgb(229, 115, 115)); // Red
                CanStartFanCleaning = false;
            }
        }

        private async Task StartFanCleaningAsync()
        {
            var result = MessageBox.Show(
                Strings.Settings_FanCleaningConfirmBody,
                Strings.Settings_FanCleaningConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            IsFanCleaningActive = true;
            _fanCleaningCts = new CancellationTokenSource();

            // The cleaning cycle sets Max itself, outside FanService. Without diagnostic mode the fan
            // keepalive / curve engine could overwrite it mid-cycle, and nothing put the user's preset
            // back afterwards. Same bracket the guided diagnostic uses.
            var presetBeforeCleaning = _fanService?.ActivePreset;
            var cleaningLease = _fanService?.AcquireFanWriteLease("Fan cleaning");

            try
            {
                _logging.Info("Starting fan cleaning cycle");
                
                await _fanCleaningService.StartCleaningAsync(
                    progress =>
                    {
                        Application.Current?.Dispatcher?.BeginInvoke(() =>
                        {
                            FanCleaningProgress = progress.Message;
                            FanCleaningProgressPercent = progress.ProgressPercent;
                        });
                    },
                    _fanCleaningCts.Token);

                _logging.Info("Fan cleaning cycle completed successfully");
                ShowStatus(Strings.Settings_FanCleaningDone, isError: false);
            }
            catch (OperationCanceledException)
            {
                _logging.Info("Fan cleaning was cancelled");
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "StartFanCleaningAsync",
                    message: "Fan cleaning failed",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_FanCleaningFailedFormat, ex.Message), isError: true);
            }
            finally
            {
                cleaningLease?.Dispose();
                RestoreFanStateAfterCleaning(presetBeforeCleaning);

                IsFanCleaningActive = false;
                FanCleaningProgress = "";
                FanCleaningProgressPercent = 0;
                _fanCleaningCts?.Dispose();
                _fanCleaningCts = null;
            }
        }

        private void RestoreFanStateAfterCleaning(FanPreset? presetBefore)
        {
            if (_fanService == null) return;

            try
            {
                if (presetBefore != null)
                {
                    _logging.Info($"[FanCleaning] Restoring preset: {presetBefore.Name}");
                    _fanService.ApplyPreset(presetBefore, immediate: true);
                }
                else
                {
                    _logging.Info("[FanCleaning] No preset was active - restoring BIOS auto control");
                    _fanService.RestoreAutoControl();
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"[FanCleaning] Fan state restore failed: {ex.Message}");
            }
        }

        private void ResetToDefaults()
        {
            var result = MessageBox.Show(
                Strings.Settings_ResetDefaultsConfirmBody,
                Strings.Settings_ResetDefaultsConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            try
            {
                // Reset all settings to defaults
                HistoryCount = 120;
                LowOverheadMode = false;
                StartMinimized = false;
                MinimizeToTrayOnClose = true;
                AutoCheckUpdates = true;
                UpdateCheckIntervalIndex = 2; // Daily
                IncludePreReleases = false;
                HotkeysEnabled = true;
                NotificationsEnabled = true;
                GameNotificationsEnabled = true;
                ModeChangeNotificationsEnabled = true;
                TemperatureWarningsEnabled = true;
                ReduceMotion = false;
                SelectedLanguage = OmenCore.Localization.Language.SystemDefault;
                UiScalePercent = OmenCore.Utils.UiScale.Default;
                StartupSafeModeGuardEnabled = true;
                StartupSafeModeWindowSeconds = 180;
                StartupSafeModeTimeoutThreshold = 2;
                EnableFirmwareFnPProfileCycle = false;

                SaveSettings();
                
                _logging.Info("Settings reset to defaults");
                ShowStatus(Strings.Settings_ResetDefaultsBody, isError: false);
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ResetToDefaults",
                    message: "Failed to reset settings",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_ResetFailedFormat, ex.Message), isError: true);
            }
        }
        
        private void CheckDriverStatus()
        {
            try
            {
                var secureBootEnabled = IsSecureBootEnabled();
                var memoryIntegrityEnabled = IsMemoryIntegrityEnabled();

                var pawnIoAvailable = IsPawnIOAvailable();

                // Check for XTU service conflict (check SERVICES not processes)
                bool xtuRunning = false;
                string? xtuServiceName = null;
                try
                {
                    var xtuServices = new[] { "XTU3SERVICE", "XtuService", "IntelXtuService" };
                    foreach (var svc in xtuServices)
                    {
                        try
                        {
                            using var sc = new System.ServiceProcess.ServiceController(svc);
                            // Check if service exists and is running
                            if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                            {
                                xtuRunning = true;
                                xtuServiceName = svc;
                                break;
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // Service doesn't exist - expected if XTU not installed
                        }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            // Service doesn't exist or access denied
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logging.Debug($"XTU service conflict check failed: {ex.Message}");
                }

                if (pawnIoAvailable)
                {
                    DriverStatusText = Strings.SettingsViewModel_DriverPawnIoInstalled;
                    DriverStatusDetail = Strings.SettingsViewModel_DriverPawnIoDetail;
                    DriverStatusColor = new SolidColorBrush(Color.FromRgb(102, 187, 106)); // Green
                }
                else if (xtuRunning)
                {
                    DriverStatusText = Strings.SettingsViewModel_DriverXtuConflict;
                    DriverStatusDetail = string.Format(Strings.SettingsViewModel_DriverXtuDetail, xtuServiceName);
                    DriverStatusColor = new SolidColorBrush(Color.FromRgb(255, 183, 77)); // Orange
                }
                else
                {
                    DriverStatusText = Strings.SettingsViewModel_DriverNone;

                    if (secureBootEnabled || memoryIntegrityEnabled)
                    {
                        var reasons = new List<string>();
                        if (secureBootEnabled) reasons.Add(Strings.SettingsViewModel_ReasonSecureBoot);
                        if (memoryIntegrityEnabled) reasons.Add(Strings.SettingsViewModel_ReasonMemoryIntegrity);

                        DriverStatusDetail =
                            string.Format(Strings.SettingsViewModel_DriverBlockedDetail, string.Join(Strings.SettingsViewModel_JoinSeparator, reasons));
                    }
                    else
                    {
                        DriverStatusDetail = Strings.SettingsViewModel_DriverInstallPawnIo;
                    }

                    DriverStatusColor = new SolidColorBrush(Color.FromRgb(239, 83, 80)); // Red
                }
            }
            catch (Exception ex)
            {
                DriverStatusText = Strings.SettingsViewModel_DriverCheckFailed;
                DriverStatusDetail = ex.Message;
                DriverStatusColor = new SolidColorBrush(Color.FromRgb(255, 183, 77)); // Orange
            }
        }

        private static bool IsPawnIOAvailable()
        {
            try
            {
                // Registry check
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
                if (key != null)
                    return true;

                // Default install path
                var defaultPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "PawnIO", "PawnIOLib.dll");
                if (System.IO.File.Exists(defaultPath))
                    return true;

                // Driver loaded check
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT * FROM Win32_SystemDriver WHERE Name LIKE '%PawnIO%'");
                return searcher.Get().Count > 0;
            }
            catch
            {
                return false;
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static bool IsSecureBootEnabled()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
                var value = key?.GetValue("UEFISecureBootEnabled");
                return value != null && Convert.ToInt32(value) == 1;
            }
            catch
            {
                return false;
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static bool IsMemoryIntegrityEnabled()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
                var value = key?.GetValue("Enabled");
                return value != null && Convert.ToInt32(value) == 1;
            }
            catch
            {
                return false;
            }
        }
        
        /// <summary>
        /// Reset EC (Embedded Controller) to factory defaults.
        /// Shows a confirmation dialog before proceeding.
        /// </summary>
        private void ResetEcToDefaults()
        {
            var result = MessageBox.Show(
                Strings.Settings_EcResetConfirmBody,
                Strings.Settings_EcResetConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            
            if (result != MessageBoxResult.Yes)
                return;
            
            try
            {
                _logging.Info("User initiated EC reset to defaults...");
                
                if (_fanService == null)
                {
                    ShowStatus(Strings.Settings_EcResetFailedBody, isError: true);
                    return;
                }
                
                var success = _fanService.ResetEcToDefaults();
                
                if (success)
                {
                    ShowStatus(Strings.Settings_EcResetSuccessBody, isError: false);
                    
                    _logging.Info("EC reset to defaults completed successfully");
                }
                else
                {
                    ShowStatus(Strings.Settings_EcResetPartialBody, isError: true);
                    
                    _logging.Warn("EC reset returned false - may have partially succeeded");
                }
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ResetEcToDefaults",
                    message: "EC reset failed",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_EcResetErrorFormat, ex.Message), isError: true);
            }
        }
        
        private void InstallDriver()
        {
            // Show info about what will be installed
            var result = MessageBox.Show(
                Strings.Settings_PawnIoInstallBody,
                Strings.Settings_PawnIoInstallTitle, 
                MessageBoxButton.OKCancel, 
                MessageBoxImage.Information);
                
            if (result != MessageBoxResult.OK)
                return;
            
            // Open PawnIO website (recommended for all systems)
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://pawnio.eu/",
                    UseShellExecute = true
                });
                
                // Refresh status after install attempt
                _ = RefreshDriverStatusAfterInstallAsync();
            }
            catch (Exception ex)
            {
                ShowStatus(string.Format(Strings.Settings_OpenBrowserFailedFormat, ex.Message), isError: true);
            }
        }

        private async Task RefreshDriverStatusAfterInstallAsync()
        {
            try
            {
                await Task.Delay(5000);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null)
                {
                    await dispatcher.InvokeAsync(CheckDriverStatus);
                }
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to refresh driver status after install prompt: {ex.Message}");
            }
        }
        
        private void LoadSystemStatus()
        {
            try
            {
                // Check Secure Boot
                var rawSecureBoot = IsSecureBootEnabled();

                // Check PawnIO availability (use the same comprehensive check as CheckDriverStatus)
                PawnIOAvailable = IsPawnIOAvailable();

                // Always reflect the hardware truth so the UI shows the actual Secure Boot state.
                // PawnIO availability is surfaced separately — the user can see both facts:
                // "Secure Boot: Enabled" + "PawnIO: Available" rather than a misleading "Disabled".
                SecureBootEnabled = rawSecureBoot;
                
                // Check OGH installation - use ServiceController to check if services are actually running
                try
                {
                    OghInstalled = false;
                    var detectedItems = new System.Collections.Generic.List<string>();
                    
                    // Check for OGH services (most reliable)
                    var oghServiceNames = new[] { "HPOmenCap", "HPOmenCommandCenter" };
                    foreach (var serviceName in oghServiceNames)
                    {
                        try
                        {
                            using var sc = new System.ServiceProcess.ServiceController(serviceName);
                            // Only count if service is RUNNING, not just installed
                            if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                            {
                                OghInstalled = true;
                                detectedItems.Add(string.Format(Strings.Settings_OghServiceLineFormat, serviceName, Strings.Settings_StateRunning));
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // Service doesn't exist - expected after uninstall
                        }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            // Service doesn't exist or access denied
                        }
                    }
                    
                    // Also check for running processes as backup
                    var processes = new[] { "OmenCommandCenterBackground", "OmenCap", "omenmqtt" };
                    foreach (var proc in processes)
                    {
                        try
                        {
                            var procs = System.Diagnostics.Process.GetProcessesByName(proc);
                            if (procs.Length > 0)
                            {
                                OghInstalled = true;
                                // Get the process path for more detail
                                var path = "";
                                try { path = procs[0].MainModule?.FileName ?? ""; }
                                catch (Exception ex)
                                {
                                    _logging.Debug($"Unable to read OGH process path for '{proc}': {ex.Message}");
                                }
                                var detail = string.IsNullOrEmpty(path) ? string.Format(Strings.Settings_OghProcessLineNoPathFormat, proc) : string.Format(Strings.Settings_OghProcessLineFormat, proc, path);
                                detectedItems.Add(detail);
                                foreach (var p in procs) p.Dispose();
                            }
                        }
                        catch (Exception ex)
                        {
                            _logging.Debug($"OGH process check failed for '{proc}': {ex.Message}");
                        }
                    }
                    
                    OghDetectionDetail = detectedItems.Count > 0 
                        ? string.Join("\n", detectedItems) 
                        : Strings.Settings_NotDetected;
                }
                catch
                {
                    OghInstalled = false;
                }
                
                // Determine fan backend
                if (PawnIOAvailable)
                    FanBackend = Strings.Settings_FanBackendWmiPawnio;
                else if (OghInstalled)
                    FanBackend = Strings.Settings_FanBackendWmiOgh;
                else if (!SecureBootEnabled)
                    FanBackend = Strings.Settings_FanBackendWmiLegacyEc;
                else
                    FanBackend = Strings.Settings_FanBackendWmiOnly;
                    
                // Perform standalone dependency audit (v2.7.0)
                RefreshStandaloneStatus();
            }
            catch (Exception ex)
            {
                _logging.Warn($"Failed to load system status: {ex.Message}");
                FanBackend = "Unknown";
            }
        }
        
        private void LoadSystemInfo()
        {
            try
            {
                var sysInfo = _systemInfoService.GetSystemInfo();
                // Use Model for display (full name like "HP OMEN by HP Laptop 17-ck2xxx")
                SystemModel = !string.IsNullOrEmpty(sysInfo.Model) ? sysInfo.Model : sysInfo.ProductName ?? "Unknown HP Product";
                CurrentBiosVersion = sysInfo.BiosVersion ?? "Unknown";
                BiosCheckStatus = Strings.SettingsViewModel_BiosCheckHint;
                BiosStatusColor = Brushes.Gray;
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "LoadSystemInfo",
                    message: "Failed to load system info for BIOS display",
                    ex: ex);
                SystemModel = Strings.Settings_BiosUnableDetect;
                CurrentBiosVersion = Strings.Settings_BiosUnableDetect;
                BiosCheckStatus = Strings.Settings_BiosReadFailed;
                BiosStatusColor = new SolidColorBrush(Color.FromRgb(255, 183, 77)); // Orange
            }
        }
        
        private async Task CheckBiosUpdatesAsync()
        {
            if (IsBiosCheckInProgress)
                return;
                
            IsBiosCheckInProgress = true;
            BiosCheckStatus = Strings.Settings_BiosChecking;
            BiosStatusColor = Brushes.Gray;
            
            try
            {
                var sysInfo = _systemInfoService.GetSystemInfo();
                var result = await _biosUpdateService.CheckForUpdatesAsync(sysInfo);
                
                LatestBiosVersion = result.LatestBiosVersion ?? "Unknown";
                BiosDownloadUrl = result.DownloadUrl ?? "";
                BiosUpdateAvailable = result.UpdateAvailable;
                
                if (result.UpdateAvailable)
                {
                    BiosCheckStatus = string.Format(Strings.Bios_UpdateAvailableFormat, result.LatestBiosVersion);
                    BiosStatusColor = new SolidColorBrush(Color.FromRgb(102, 187, 106)); // Green
                }
                else if (!string.IsNullOrEmpty(result.LatestBiosVersion))
                {
                    BiosCheckStatus = Strings.Settings_BiosUpToDate;
                    BiosStatusColor = new SolidColorBrush(Color.FromRgb(102, 187, 106)); // Green
                }
                else
                {
                    BiosCheckStatus = result.Message;
                    BiosStatusColor = new SolidColorBrush(Color.FromRgb(255, 183, 77)); // Orange
                }
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "CheckBiosUpdatesAsync",
                    message: "Failed to check for BIOS updates",
                    ex: ex);
                BiosCheckStatus = string.Format(Strings.Bios_ErrorFormat, ex.Message);
                BiosStatusColor = new SolidColorBrush(Color.FromRgb(239, 83, 80)); // Red
            }
            finally
            {
                IsBiosCheckInProgress = false;
            }
        }
        
        private void DownloadBiosUpdate()
        {
            if (string.IsNullOrEmpty(BiosDownloadUrl))
                return;
                
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = BiosDownloadUrl,
                    UseShellExecute = true
                });
                _logging.Info($"Opened BIOS download URL: {BiosDownloadUrl}");
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "DownloadBiosUpdate",
                    message: "Failed to open BIOS download URL",
                    ex: ex);
                // Fallback to HP support page
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://support.hp.com/drivers",
                    UseShellExecute = true
                });
            }
        }

        #endregion
        
        #region HP Bloatware Removal
        
        private bool _isScanningBloatware;
        private int _bloatwareCount;
        private string _bloatwareList = "";
        private string _bloatwareProgress = "";
        
        public bool IsScanningBloatware
        {
            get => _isScanningBloatware;
            set { _isScanningBloatware = value; OnPropertyChanged(); }
        }
        
        public int BloatwareCount
        {
            get => _bloatwareCount;
            set { _bloatwareCount = value; OnPropertyChanged(); }
        }
        
        public string BloatwareList
        {
            get => _bloatwareList;
            set { _bloatwareList = value; OnPropertyChanged(); }
        }
        
        public string BloatwareProgress
        {
            get => _bloatwareProgress;
            set { _bloatwareProgress = value; OnPropertyChanged(); }
        }
        
        public event Action? NavigateToBloatwareRequested;
        public ICommand ScanBloatwareCommand { get; }
        public ICommand RemoveBloatwareCommand { get; }
        public ICommand NavigateToBloatwareCommand { get; }
        
        private async Task ScanBloatwareAsync()
        {
            if (IsScanningBloatware) return;
            
            IsScanningBloatware = true;
            BloatwareProgress = Strings.S2_BloatwareScanningProgress;
            BloatwareList = Strings.S2_BloatwareScanningList;
            BloatwareCount = 0;
            
            try
            {
                var bloatware = new System.Collections.Generic.List<string>();
                
                // Common HP bloatware package names — comprehensive list for Omen/Victus/HP systems
                var bloatwarePackages = new[]
                {
                    "AD2F1837.HPSystemEventUtility",
                    "AD2F1837.HPAudioSwitch", 
                    "AD2F1837.HPConnectionOptimizer",
                    "AD2F1837.HPDocumentation",
                    "AD2F1837.HPJumpStarts",
                    "AD2F1837.HPPrivacySettings",
                    "AD2F1837.HPQuickDrop",
                    "AD2F1837.HPSureClick",
                    "AD2F1837.HPSureRun",
                    "AD2F1837.HPSureSense",
                    "AD2F1837.HPTouchpointManager",
                    "AD2F1837.myHP",
                    "AD2F1837.HPEnhancedLighting",
                    "AD2F1837.HPSmart",
                    "AD2F1837.HPPCHardwareDiagnosticsWindows",
                    "AD2F1837.HPDesktopSupportUtilities",
                    "AD2F1837.HPInc.EnergyStar",
                    "AD2F1837.HPWorkWell",
                    "AD2F1837.HPAccessoryCenter",
                    "AD2F1837.HPSystemInformation",
                    "AD2F1837.HPQuickTouch",
                    "AD2F1837.HPPowerManager",
                    "AD2F1837.OMENCommandCenter",
                    "AD2F1837.OMENCommandCenterDev",
                    "AD2F1837.OMENCommandCenter_Beta",
                    "HPInc.HPGamingHub",
                };
                
                await Task.Run(() =>
                {
                    // Scan for all HP AppX packages (AD2F1837.HP*, AD2F1837.OMEN*, HPInc.*)
                    // Do NOT include Realtek - those are audio/network drivers, not bloatware
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"Get-AppxPackage | Where-Object { $_.Name -like 'AD2F1837.HP*' -or $_.Name -like 'AD2F1837.OMEN*' -or $_.Name -like 'AD2F1837.myHP*' -or $_.Name -like 'HPInc.HP*' } | Select-Object -ExpandProperty Name\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    
                    using var process = Process.Start(psi);
                    if (process != null)
                    {
                        // Read first, then wait: PowerShell writes both pipes, and reading one to
                        // completion before the other could also deadlock on a full buffer.
                        var outputTask = process.StandardOutput.ReadToEndAsync();
                        var errorTask = process.StandardError.ReadToEndAsync();
                        var exited = ProcessWait.TryWait(process, 30000);
                        var output = ProcessWait.Complete(outputTask);
                        var errors = ProcessWait.Complete(errorTask);

                        if (!exited)
                        {
                            _logging.Warn("HP package scan timed out after 30s");
                        }
                        
                        if (!string.IsNullOrWhiteSpace(errors))
                        {
                            _logging.Warn($"Bloatware scan stderr: {errors.Trim()}");
                        }
                        
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var line in lines)
                        {
                            var trimmed = line.Trim();
                            if (!string.IsNullOrEmpty(trimmed) && !bloatware.Contains(trimmed))
                            {
                                // Never include HP Support Assistant — it's useful
                                if (trimmed.Contains("HPSupportAssistant", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                    
                                bloatware.Add(trimmed);
                            }
                        }
                    }
                });
                
                BloatwareCount = bloatware.Count;
                
                if (bloatware.Count == 0)
                {
                    BloatwareList = Strings.S2_BloatwareClean;
                }
                else
                {
                    BloatwareList = string.Format(Strings.S2_BloatwareFoundFormat, bloatware.Count) + "\n\n" +
                                  string.Join("\n", bloatware.Select(p => $"• {p.Replace("AD2F1837.", "").Replace("HPInc.", "")}"));
                }
                
                _logging.Info($"Bloatware scan complete: {bloatware.Count} package(s) found");
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ScanBloatwareAsync",
                    message: "Failed to scan for bloatware",
                    ex: ex);
                BloatwareList = string.Format(Strings.S2_BloatwareScanFailedFormat, ex.Message);
            }
            finally
            {
                IsScanningBloatware = false;
            }
        }
        
        private async Task RemoveBloatwareAsync()
        {
            if (BloatwareCount == 0)
            {
                ShowStatus(Strings.Settings_NoBloatware, isError: false);
                return;
            }
            
            var result = MessageBox.Show(
                string.Format(Strings.Settings_BloatwareRemoveBodyFormat, BloatwareCount),
                Strings.Settings_BloatwareRemoveTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
                
            if (result != MessageBoxResult.Yes)
                return;
                
            IsScanningBloatware = true;
            BloatwareProgress = Strings.S2_BloatwareStarting;
            BloatwareList = Strings.S2_BloatwareRemoving;
            
            try
            {
                var removed = 0;
                var failed = 0;
                var failedNames = new System.Collections.Generic.List<string>();
                var packageNames = new System.Collections.Generic.List<string>();
                
                // First get the list of packages to remove — matches scan filter exactly
                BloatwareProgress = Strings.S2_BloatwareStep1;
                await Task.Run(() =>
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"Get-AppxPackage | Where-Object { ($_.Name -like 'AD2F1837.HP*' -or $_.Name -like 'AD2F1837.OMEN*' -or $_.Name -like 'AD2F1837.myHP*' -or $_.Name -like 'HPInc.HP*') -and $_.Name -notlike '*HPSupportAssistant*' } | Select-Object -ExpandProperty Name\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    
                    using var process = Process.Start(psi);
                    if (process != null)
                    {
                        var outputTask = process.StandardOutput.ReadToEndAsync();
                        if (!ProcessWait.TryWait(process, 30000))
                        {
                            _logging.Warn("Package list query timed out after 30s");
                            return;
                        }

                        var output = ProcessWait.Complete(outputTask);
                        packageNames.AddRange(output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)));
                    }
                });
                
                BloatwareProgress = string.Format(Strings.S2_BloatwareStep2CountFormat, packageNames.Count);
                var total = packageNames.Count;
                var current = 0;
                
                // Remove each package individually with progress
                // Use -ErrorAction SilentlyContinue to handle provisioned packages gracefully
                foreach (var packageName in packageNames)
                {
                    current++;
                    var friendlyName = packageName.Replace("AD2F1837.", "").Replace("HPInc.", "");
                    BloatwareProgress = string.Format(Strings.S2_BloatwareStep2ItemFormat, current, total, friendlyName);
                    
                    await Task.Run(() =>
                    {
                        // Try normal removal first, then try with -AllUsers for provisioned packages
                        var psi = new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"" +
                                $"try {{ Get-AppxPackage -Name '{packageName}' | Remove-AppxPackage -ErrorAction Stop }} " +
                                $"catch {{ " +
                                $"  try {{ Get-AppxPackage -AllUsers -Name '{packageName}' | Remove-AppxPackage -AllUsers -ErrorAction Stop }} " +
                                $"  catch {{ " +
                                $"    try {{ Get-AppxProvisionedPackage -Online | Where-Object {{ $_.DisplayName -eq '{packageName}' }} | Remove-AppxProvisionedPackage -Online -ErrorAction Stop }} " +
                                $"    catch {{ throw $_ }} " +
                                $"  }} " +
                                $"}}\"",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        };
                        
                        using var process = Process.Start(psi);
                        if (process != null)
                        {
                            var stdoutTask = process.StandardOutput.ReadToEndAsync();
                            var stderrTask = process.StandardError.ReadToEndAsync();
                            var exited = ProcessWait.TryWait(process, 60000);
                            ProcessWait.Complete(stdoutTask); // drained so the pipe cannot fill; only stderr is read
                            var stderr = ProcessWait.Complete(stderrTask);

                            if (!exited)
                            {
                                failed++;
                                failedNames.Add(string.Format(Strings.Settings_TimedOutFormat, friendlyName));
                                _logging.Warn($"Removal timed out after 60s: {packageName}");
                            }
                            else if (process.ExitCode == 0 || string.IsNullOrWhiteSpace(stderr))
                            {
                                removed++;
                                _logging.Info($"Removed: {packageName}");
                            }
                            else
                            {
                                // Check if it's an access denied error
                                if (stderr.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                                    stderr.Contains("0x80070005", StringComparison.OrdinalIgnoreCase))
                                {
                                    failed++;
                                    failedNames.Add($"{friendlyName} ({Strings.S2_NeedsAdminSuffix})");
                                    _logging.Warn($"Access denied removing: {packageName} - needs elevation");
                                }
                                else
                                {
                                    failed++;
                                    failedNames.Add(friendlyName);
                                    _logging.Warn($"Failed to remove: {packageName} — {stderr.Trim()}");
                                }
                            }
                        }
                    });
                }
                
                BloatwareProgress = Strings.S2_BloatwareStep3;
                
                var resultText = Strings.S2_BloatwareResultHeader + "\n\n" +
                              string.Format(Strings.S2_BloatwareResultRemovedFormat, removed) + "\n" +
                              string.Format(Strings.S2_BloatwareResultFailedFormat, failed) + "\n";
                
                if (failedNames.Count > 0)
                {
                    resultText += "\n" + Strings.S2_BloatwareFailedListHeader + "\n" + string.Join("\n", failedNames.Select(n => $"  ✗ {n}"));
                    
                    if (failedNames.Any(n => n.Contains(Strings.S2_NeedsAdminSuffix)))
                    {
                        resultText += "\n\n" + Strings.S2_BloatwareNeedsAdminTip;
                    }
                }
                
                resultText += "\n\n" + Strings.S2_BloatwareRescanNote;
                BloatwareList = resultText;
                BloatwareCount = 0;
                
                _logging.Info($"Bloatware removal complete: {removed} removed, {failed} failed");
                
                var msgText = string.Format(Strings.S2_BloatwareRemovedCountFormat, removed);
                if (failed > 0)
                {
                    msgText += "\n\n" + string.Format(Strings.Settings_BloatwareFailedPackagesFormat, failed);
                    if (failedNames.Any(n => n.Contains(Strings.S2_NeedsAdminSuffix)))
                    {
                        msgText += "\n\n" + Strings.Settings_BloatwareNeedsAdmin;
                    }
                }
                msgText += "\n\n" + Strings.Settings_BloatwareRestartNote;
                
                ShowStatus(msgText, isError: false);
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "RemoveBloatwareAsync",
                    message: "Failed to remove bloatware",
                    ex: ex);
                BloatwareList = string.Format(Strings.Settings_BloatwareRemoveFailedStatus, ex.Message);
                ShowStatus(string.Format(Strings.Settings_RemoveBloatwareFailedFormat, ex.Message), isError: true);
            }
            finally
            {
                IsScanningBloatware = false;
            }
        }
        
        #endregion
        
        #region Profile Management
        
        private async Task ImportProfileAsync()
        {
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = Strings.Settings_ImportDialogTitle,
                    Filter = Strings.Settings_ProfileFilter,
                    DefaultExt = ".omencore"
                };
                
                if (dialog.ShowDialog() != true)
                    return;
                
                var fileName = dialog.FileName;
                if (string.IsNullOrEmpty(fileName))
                    return;
                
                var profile = await _profileExportService.ImportProfileAsync(fileName);
                if (profile == null)
                {
                    ShowStatus(Strings.Settings_ImportFailedBody, isError: true);
                    return;
                }
                
                // Show import options dialog
                var result = MessageBox.Show(
                    string.Format(Strings.Settings_ImportConfirmFormat, Path.GetFileName(fileName), profile.FanPresets?.Count ?? 0, profile.PerformanceModes?.Count ?? 0, profile.GpuOcProfiles?.Count ?? 0),
                    Strings.Settings_ImportConfirmTitle,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                
                if (result != MessageBoxResult.Yes)
                    return;
                
                _profileExportService.ApplyProfile(profile, _config);
                _configService.Save(_config);
                
                _logging.Info($"Profile imported successfully from {fileName}");
                
                ShowStatus(Strings.Settings_ProfileImportCompleteBody, isError: false);
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ImportProfileAsync",
                    message: "Failed to import profile",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_ImportErrorFormat, ex.Message), isError: true);
            }
        }
        
        private async Task ExportProfileAsync()
        {
            try
            {
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = Strings.Settings_ExportDialogTitle,
                    Filter = Strings.Settings_ProfileFilter,
                    DefaultExt = ".omencore",
                    FileName = $"omencore-profile-{DateTime.Now:yyyy-MM-dd}.omencore"
                };
                
                if (dialog.ShowDialog() != true)
                    return;
                
                await _profileExportService.ExportProfileAsync(dialog.FileName, _config);
                
                _logging.Info($"Profile exported successfully to {dialog.FileName}");
                
                ShowStatus(string.Format(Strings.Settings_ProfileExportedToStatusFormat, dialog.FileName), isError: false);
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ExportProfileAsync",
                    message: "Failed to export profile",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_ExportErrorFormat, ex.Message), isError: true);
            }
        }
        
        private async Task ExportDiagnosticsAsync()
        {
            try
            {
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = Strings.Settings_ExportDiagDialogTitle,
                    Filter = Strings.S2_DiagZipFilter,
                    DefaultExt = ".zip",
                    FileName = $"omencore-diagnostics-{DateTime.Now:yyyy-MM-dd-HHmmss}.zip"
                };
                
                if (dialog.ShowDialog() != true)
                    return;
                
                var exportedPath = await _diagnosticsExportService.CollectAndExportAsync(
                    wmiController: _wmiBios,
                    monitoringService: _hardwareMonitoringService,
                    fanService: _fanService);
                
                // Copy to user-selected location if export succeeded
                if (exportedPath != null && File.Exists(exportedPath))
                {
                    File.Copy(exportedPath, dialog.FileName, overwrite: true);
                    try { File.Delete(exportedPath); }
                    catch (Exception ex)
                    {
                        _logging.Debug($"Failed to delete temporary diagnostics export '{exportedPath}': {ex.Message}");
                    }
                }
                
                _logging.Info($"Diagnostics exported successfully to {dialog.FileName}");
                
                ShowStatus(string.Format(Strings.Settings_DiagExportedToStatusFormat, dialog.FileName), isError: false);
            }
            catch (Exception ex)
            {
                _logging.ErrorWithContext(
                    component: "SettingsViewModel",
                    operation: "ExportDiagnosticsAsync",
                    message: "Failed to export diagnostics",
                    ex: ex);
                ShowStatus(string.Format(Strings.Settings_ExportDiagErrorFormat, ex.Message), isError: true);
            }
        }
        
        #endregion
        
        private static class NativeMethods
        {
            public const uint GENERIC_READ = 0x80000000;
            public const uint GENERIC_WRITE = 0x40000000;
            public const uint FILE_SHARE_READ = 0x00000001;
            public const uint FILE_SHARE_WRITE = 0x00000002;
            
            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);
        }

        public class AutomationRuleEditorItem : ViewModelBase
        {
            private string _id = Guid.NewGuid().ToString();
            private string _name = "New automation rule";
            private bool _enabled = true;
            private int _priority = 50;
            private TriggerType _trigger = TriggerType.Time;
            private string _startTimeText = "18:00";
            private string _endTimeText = "23:00";
            private int _batteryThreshold = 30;
            private string _batteryCondition = "Below";
            private string _acPowerState = "Connected";
            private int _temperatureThreshold = 85;
            private string _temperatureCondition = "Above";
            private string _temperatureSensor = "CPU";
            private int _idleMinutes = 15;
            private string _processName = string.Empty;
            private string _wiFiSsid = string.Empty;
            private string _lidState = "Closed";
            private string _fanPreset = string.Empty;
            private string _performanceMode = string.Empty;

            public IEnumerable<TriggerType> SupportedTriggerTypes => AutomationRuleSchemaValidator.SupportedTriggerTypes;
            public IEnumerable<string> BatteryConditions { get; } = new[] { "Below", "Above" };
            public IEnumerable<string> AcPowerStates { get; } = new[] { "Connected", "Disconnected" };
            public IEnumerable<string> LidStates { get; } = new[] { "Closed", "Open" };
            public IEnumerable<string> TemperatureConditions { get; } = new[] { "Above", "Below" };
            public IEnumerable<string> TemperatureSensors { get; } = new[] { "CPU", "GPU" };
            public IEnumerable<string> FanPresetOptions { get; } = new[] { string.Empty, "Auto", "Silent", "Gaming", "Extreme", "Max" };
            public IEnumerable<string> PerformanceModeOptions { get; } = new[] { string.Empty, "Balanced", "Performance", "Quiet" };

            public string Id { get => _id; set => SetProperty(ref _id, value); }
            public string Name { get => _name; set => UpdateField(ref _name, value); }
            public bool Enabled { get => _enabled; set => UpdateField(ref _enabled, value); }
            public int Priority { get => _priority; set => UpdateField(ref _priority, Math.Clamp(value, 1, 999)); }

            public TriggerType Trigger
            {
                get => _trigger;
                set
                {
                    if (SetProperty(ref _trigger, value))
                    {
                        OnPropertyChanged(nameof(IsTimeTrigger));
                        OnPropertyChanged(nameof(IsBatteryTrigger));
                        OnPropertyChanged(nameof(IsACPowerTrigger));
                        OnPropertyChanged(nameof(IsTemperatureTrigger));
                        OnPropertyChanged(nameof(IsIdleTrigger));
                        OnPropertyChanged(nameof(IsProcessTrigger));
                        OnPropertyChanged(nameof(IsWiFiTrigger));
                        OnPropertyChanged(nameof(IsLidTrigger));
                        OnPropertyChanged(nameof(ValidationMessage));
                        OnPropertyChanged(nameof(IsRuleValid));
                    }
                }
            }

            public bool IsTimeTrigger => Trigger == TriggerType.Time;
            public bool IsBatteryTrigger => Trigger == TriggerType.Battery;
            public bool IsACPowerTrigger => Trigger == TriggerType.ACPower;
            public bool IsTemperatureTrigger => Trigger == TriggerType.Temperature;
            public bool IsIdleTrigger => Trigger == TriggerType.Idle;
            public bool IsProcessTrigger => Trigger == TriggerType.Process;
            public bool IsWiFiTrigger => Trigger == TriggerType.WiFiSSID;
            public bool IsLidTrigger => Trigger == TriggerType.LidState;

            public string StartTimeText { get => _startTimeText; set => UpdateField(ref _startTimeText, value); }
            public string EndTimeText { get => _endTimeText; set => UpdateField(ref _endTimeText, value); }
            public int BatteryThreshold { get => _batteryThreshold; set => UpdateField(ref _batteryThreshold, Math.Clamp(value, 1, 100)); }
            public string BatteryCondition { get => _batteryCondition; set => UpdateField(ref _batteryCondition, value); }
            public string AcPowerState { get => _acPowerState; set => UpdateField(ref _acPowerState, value); }
            public int TemperatureThreshold { get => _temperatureThreshold; set => UpdateField(ref _temperatureThreshold, Math.Clamp(value, 1, 110)); }
            public string TemperatureCondition { get => _temperatureCondition; set => UpdateField(ref _temperatureCondition, value); }
            public string TemperatureSensor { get => _temperatureSensor; set => UpdateField(ref _temperatureSensor, value); }
            public int IdleMinutes { get => _idleMinutes; set => UpdateField(ref _idleMinutes, Math.Clamp(value, 1, 999)); }
            public string ProcessName { get => _processName; set => UpdateField(ref _processName, value); }
            public string WiFiSSID { get => _wiFiSsid; set => UpdateField(ref _wiFiSsid, value); }
            public string LidState { get => _lidState; set => UpdateField(ref _lidState, value); }
            public string FanPreset { get => _fanPreset; set => UpdateField(ref _fanPreset, value); }
            public string PerformanceMode { get => _performanceMode; set => UpdateField(ref _performanceMode, value); }

            public string ValidationMessage =>
                AutomationRuleSchemaValidator.TryValidate(ToAutomationRule(), out var error)
                    ? Strings.Automation_ValidationReady
                    : DisplayNames.AutomationError(error);

            /// <summary>
            /// Canonical validity flag for the XAML state triggers. They used to compare
            /// <see cref="ValidationMessage"/> against the English literal "Ready", which never
            /// matches once that message is localized ("就绪"), so a valid rule kept the red
            /// error styling under zh/ru/tr. State is derived here; the text stays display-only.
            /// </summary>
            public bool IsRuleValid => AutomationRuleSchemaValidator.TryValidate(ToAutomationRule(), out _);

            public AutomationRule ToAutomationRule()
            {
                var triggerData = new TriggerConfig();
                switch (Trigger)
                {
                    case TriggerType.Time:
                        triggerData.StartTime = TimeSpan.TryParse(StartTimeText, out var start) ? start : null;
                        triggerData.EndTime = TimeSpan.TryParse(EndTimeText, out var end) ? end : null;
                        break;
                    case TriggerType.Battery:
                        triggerData.BatteryThreshold = BatteryThreshold;
                        triggerData.BatteryCondition = BatteryCondition;
                        break;
                    case TriggerType.ACPower:
                        triggerData.ACConnected = string.Equals(AcPowerState, "Connected", StringComparison.OrdinalIgnoreCase);
                        break;
                    case TriggerType.Temperature:
                        triggerData.TemperatureThreshold = TemperatureThreshold;
                        triggerData.TemperatureCondition = TemperatureCondition;
                        triggerData.TemperatureSensor = TemperatureSensor;
                        break;
                    case TriggerType.Idle:
                        triggerData.IdleMinutes = IdleMinutes;
                        break;
                    case TriggerType.Process:
                        triggerData.ProcessName = ProcessName;
                        break;
                    case TriggerType.WiFiSSID:
                        triggerData.WiFiSSID = WiFiSSID;
                        break;
                    case TriggerType.LidState:
                        triggerData.LidClosed = string.Equals(LidState, "Closed", StringComparison.OrdinalIgnoreCase);
                        break;
                }

                var actions = new List<RuleAction>();
                if (!string.IsNullOrWhiteSpace(FanPreset))
                {
                    actions.Add(new RuleAction { Type = ActionType.SetFanPreset, Parameter = FanPreset });
                }

                if (!string.IsNullOrWhiteSpace(PerformanceMode))
                {
                    actions.Add(new RuleAction { Type = ActionType.SetPerformanceMode, Parameter = PerformanceMode });
                }

                return new AutomationRule
                {
                    Id = Id,
                    Name = Name,
                    Enabled = Enabled,
                    Priority = Priority,
                    Trigger = Trigger,
                    TriggerData = triggerData,
                    Actions = actions
                };
            }

            public static AutomationRuleEditorItem FromAutomationRule(AutomationRule rule)
            {
                return new AutomationRuleEditorItem
                {
                    Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString() : rule.Id,
                    Name = string.IsNullOrWhiteSpace(rule.Name) ? "Imported automation rule" : rule.Name,
                    Enabled = rule.Enabled,
                    Priority = rule.Priority,
                    Trigger = AutomationRuleSchemaValidator.IsSupportedTriggerType(rule.Trigger) ? rule.Trigger : TriggerType.Time,
                    StartTimeText = rule.TriggerData.StartTime?.ToString(@"hh\:mm") ?? "18:00",
                    EndTimeText = rule.TriggerData.EndTime?.ToString(@"hh\:mm") ?? "23:00",
                    BatteryThreshold = rule.TriggerData.BatteryThreshold ?? 30,
                    BatteryCondition = string.IsNullOrWhiteSpace(rule.TriggerData.BatteryCondition) ? "Below" : rule.TriggerData.BatteryCondition,
                    AcPowerState = rule.TriggerData.ACConnected == false ? "Disconnected" : "Connected",
                    TemperatureThreshold = rule.TriggerData.TemperatureThreshold ?? 85,
                    TemperatureCondition = string.IsNullOrWhiteSpace(rule.TriggerData.TemperatureCondition) ? "Above" : rule.TriggerData.TemperatureCondition,
                    TemperatureSensor = string.IsNullOrWhiteSpace(rule.TriggerData.TemperatureSensor) ? "CPU" : rule.TriggerData.TemperatureSensor,
                    IdleMinutes = rule.TriggerData.IdleMinutes ?? 15,
                    ProcessName = rule.TriggerData.ProcessName ?? string.Empty,
                    WiFiSSID = rule.TriggerData.WiFiSSID ?? string.Empty,
                    LidState = rule.TriggerData.LidClosed == false ? "Open" : "Closed",
                    FanPreset = rule.Actions.FirstOrDefault(a => a.Type == ActionType.SetFanPreset)?.Parameter ?? string.Empty,
                    PerformanceMode = rule.Actions.FirstOrDefault(a => a.Type == ActionType.SetPerformanceMode)?.Parameter ?? string.Empty
                };
            }

            private void UpdateField<T>(ref T field, T value)
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(ValidationMessage));
                        OnPropertyChanged(nameof(IsRuleValid));
                }
            }
        }

        public void Dispose()
        {
            StopScheduleTimer();
            _scheduleTimer = null;
            _fanCleaningCts?.Cancel();
            _fanCleaningCts?.Dispose();
            _fanCleaningCts = null;
        }
    }

    /// <summary>A single entry returned by the settings search feature. TabName/Description are the
    /// localized strings shown in the results list; TabKey is the canonical English tab name used to
    /// locate the target tab in <c>SettingsTabs</c>.</summary>
    public sealed record SettingsSearchResult(string TabName, string Description, string TabKey);
}
