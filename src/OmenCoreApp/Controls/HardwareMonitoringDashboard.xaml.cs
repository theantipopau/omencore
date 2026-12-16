using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using OmenCore;
using OmenCore.Services;
using OmenCore.Models;
using OmenCore.Localization;
using OmenCore.Utils;
using OmenCore.ViewModels;

namespace OmenCore.Controls
{
    public partial class HardwareMonitoringDashboard : UserControl, INotifyPropertyChanged
    {
        private MainViewModel? _mainViewModel;
        private DashboardViewModel? _dashboardViewModel;
        // Display projection of Core SystemAlert objects (canonical English in Core, localized
        // here via AlertDisplay - see Utils/AlertDisplay.cs).
        private readonly ObservableCollection<AlertDisplayItem> _alerts;
        private readonly Queue<double> _cpuTempHistory = new(60); // Last 60 data points
        private readonly Queue<double> _gpuTempHistory = new(60);
        private readonly Queue<double> _powerHistory = new(60);
        private double _previousPower;
        private bool _isInitialized;
        private bool _showingNoDataPlaceholders;
        private double _cachedBatteryHealth = -1; // Cached battery capacity health (expensive to query)
        private DateTime _lastBatteryHealthCheck = DateTime.MinValue;
        private bool _chartsSuppressed; // True when window is minimized or page is hidden
        private DateTime _lastChartRefreshUtc = DateTime.MinValue;
        private DateTime _lastAlertRefreshUtc = DateTime.MinValue;
        private bool _stateChangeSubscribed; // Guard against duplicate StateChanged subscriptions on repeated Loaded events
        private static readonly SolidColorBrush ChartPowerBrush = CreateFrozenBrush(Color.FromRgb(214, 162, 26));
        private static readonly SolidColorBrush ChartTempBrush = CreateFrozenBrush(Color.FromRgb(226, 89, 54));
        private static readonly SolidColorBrush ChartCautionBrush = CreateFrozenBrush(Color.FromRgb(218, 126, 49));
        private static readonly SolidColorBrush ChartBatteryBrush = CreateFrozenBrush(Color.FromRgb(73, 196, 92));
        private static readonly SolidColorBrush ChartFanBrush = CreateFrozenBrush(Color.FromRgb(38, 198, 218));
        private static readonly SolidColorBrush ChartGridBrush = CreateFrozenBrush(Color.FromRgb(60, 60, 70));
        private static readonly SolidColorBrush ChartLabelBrush = CreateFrozenBrush(Color.FromRgb(130, 132, 148));
        private static readonly SolidColorBrush ChartMutedTextBrush = CreateFrozenBrush(Color.FromRgb(150, 150, 160));
        private static readonly SolidColorBrush ChartValueLabelBackgroundBrush = CreateFrozenBrush(Color.FromArgb(210, 34, 38, 52));
        private static readonly SolidColorBrush ChartMarkerStrokeBrush = CreateFrozenBrush(Color.FromRgb(245, 247, 255));
        private static readonly DoubleCollection ChartGridDash = CreateFrozenDash();

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static DoubleCollection CreateFrozenDash()
        {
            var dash = new DoubleCollection { 4, 2 };
            dash.Freeze();
            return dash;
        }

        private async Task RunOnUiAsync(Func<Task> action)
        {
            if (Dispatcher.CheckAccess())
            {
                await action();
                return;
            }

            await Dispatcher.InvokeAsync(action).Task.Unwrap();
        }
        
        /// <summary>
        /// Static reference to allow manual initialization from outside
        /// </summary>
        public static HardwareMonitoringDashboard? Instance { get; private set; }

        public HardwareMonitoringDashboard()
        {
            Instance = this;
            InitializeComponent();
            App.Logging.Info("[Dashboard] Constructor called - InitializeComponent() complete");

            _alerts = new ObservableCollection<AlertDisplayItem>();
            AlertsListBox.ItemsSource = _alerts;

            // Initialize data
            Loaded += HardwareMonitoringDashboard_Loaded;
            Unloaded += HardwareMonitoringDashboard_Unloaded;
            DataContextChanged += HardwareMonitoringDashboard_DataContextChanged;
            IsVisibleChanged += HardwareMonitoringDashboard_IsVisibleChanged;
            
            App.Logging.Info("[Dashboard] Constructor completed, waiting for Loaded event and DataContext");
        }

        private void HardwareMonitoringDashboard_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            App.Logging.Info($"[Dashboard.DataContextChanged] Old: {e.OldValue?.GetType()?.Name ?? "null"}, New: {e.NewValue?.GetType()?.Name ?? "null"}");
            
            if (_isInitialized) return;

            // Get MainViewModel from new DataContext
            _mainViewModel = e.NewValue as MainViewModel;
            _dashboardViewModel = _mainViewModel?.Dashboard;

            // If dashboard VM not available yet, we'll listen for MainViewModel.Dashboard property changes

            if (_mainViewModel == null)
            {
                App.Logging.Warn("[Dashboard.DataContextChanged] New DataContext is not MainViewModel, will try again on Loaded");
                return;
            }
            App.Logging.Info("[Dashboard.DataContextChanged] Successfully cast DataContext to MainViewModel, calling InitializeWithViewModel()");
            InitializeWithViewModel();
        }
        
        private void InitializeWithViewModel()
        {
            if (_isInitialized || _mainViewModel == null) return;
            
            App.Logging.Info("[Dashboard] InitializeWithViewModel() called - using shared monitoring sample stream");
            
            // Prefer subscribing to DashboardViewModel if available so the dashboard uses the same sample source as the tray
            if (_dashboardViewModel != null)
            {
                _dashboardViewModel.PropertyChanged += DashboardViewModel_PropertyChanged;
            }
            else
            {
                // Dashboard VM not created yet; subscribe to MainViewModel to detect when it appears and to latest-sample updates
                _mainViewModel.PropertyChanged += MainViewModel_PropertyChanged;
            }
            
            _isInitialized = true;
            
            // Perform initial update async
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);  // Wait 1 second to allow service to send first sample
                await RunOnUiAsync(async () =>
                {
                    await UpdateMetricsAsync();
                    await CheckForAlertsAsync();
                });
            });
        }
        
        private async void MainViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.LatestMonitoringSample))
            {
                await RunOnUiAsync(HandleMonitoringSignalAsync);
                return;
            }

            if (e.PropertyName == nameof(MainViewModel.Dashboard))
            {
                // Dashboard VM created later; attach to its PropertyChanged and stop listening to MainViewModel for this
                try
                {
                    _dashboardViewModel = _mainViewModel?.Dashboard;
                    if (_dashboardViewModel != null && _mainViewModel != null)
                    {
                        _dashboardViewModel.PropertyChanged += DashboardViewModel_PropertyChanged;
                        _mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
                        App.Logging.Info("[Dashboard] Attached to DashboardViewModel.PropertyChanged and detached MainViewModel listener");
                    }
                }
                catch (Exception ex)
                {
                    App.Logging.Warn($"[Dashboard] Failed to attach to DashboardViewModel: {ex.Message}");
                }
            }
        }

        private async void DashboardViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DashboardViewModel.LatestMonitoringSample))
            {
                await RunOnUiAsync(HandleMonitoringSignalAsync);
            }
        }

#pragma warning disable CS1998 // Async method lacks 'await' - fire-and-forget InvokeAsync is intentional
        private async void HardwareMonitoringDashboard_Loaded(object sender, RoutedEventArgs e)
#pragma warning restore CS1998
        {
            App.Logging.Info($"[Dashboard.Loaded] Control loaded, _isInitialized: {_isInitialized}, _mainViewModel: {(_mainViewModel != null ? "OK" : "NULL")}");
            
            // If not initialized yet, try to get ViewModel from DataContext now
            if (!_isInitialized)
            {
                _mainViewModel = DataContext as MainViewModel;
                if (_mainViewModel != null)
                {
                    App.Logging.Info("[Dashboard.Loaded] Got MainViewModel from DataContext, initializing now");
                    InitializeWithViewModel();
                }
                else
                {
                    App.Logging.Warn("[Dashboard.Loaded] DataContext is still not MainViewModel - showing placeholders");
                    ShowNoDataPlaceholders();
                    return;
                }
            }

            // Draw charts
            _ = RunOnUiAsync(async () =>
            {
                await Task.Delay(200);
                await RefreshAllChartsAsync();
            });

            // Subscribe to main window state changes for chart suppression.
            // Guard with a flag — the Loaded event fires on every tab-show in a TabControl,
            // and re-subscribing without unsubscribing would leak duplicate handlers.
            if (!_stateChangeSubscribed && Application.Current?.MainWindow is Window mainWin)
            {
                mainWin.StateChanged += MainWindow_StateChanged;
                _stateChangeSubscribed = true;
            }
            UpdateChartSuppression();
        }

        private void HardwareMonitoringDashboard_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            UpdateChartSuppression();
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            UpdateChartSuppression();
        }

        private void UpdateChartSuppression()
        {
            var window = Application.Current?.MainWindow;
            bool minimized = window?.WindowState == WindowState.Minimized;
            _chartsSuppressed = minimized || !this.IsVisible;
            _dashboardViewModel?.SetTelemetryProjectionEnabled(!_chartsSuppressed);
        }

        private void HardwareMonitoringDashboard_Unloaded(object sender, RoutedEventArgs e)
        {
            if (Application.Current?.MainWindow is Window w)
            {
                w.StateChanged -= MainWindow_StateChanged;
                _stateChangeSubscribed = false;
            }

            _dashboardViewModel?.SetTelemetryProjectionEnabled(false);
            
            // Unsubscribe from PropertyChanged to prevent memory leaks
            if (_mainViewModel != null)
            {
                _mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
            }
        }

        private async Task HandleMonitoringSignalAsync()
        {
            try
            {
                if (_chartsSuppressed)
                {
                    return;
                }

                await UpdateMetricsAsync();

                var now = DateTime.UtcNow;
                if ((now - _lastAlertRefreshUtc) >= TimeSpan.FromSeconds(2))
                {
                    _lastAlertRefreshUtc = now;
                    await CheckForAlertsAsync();
                }

                if ((now - _lastChartRefreshUtc) >= TimeSpan.FromSeconds(5))
                {
                    _lastChartRefreshUtc = now;
                    await RefreshAllChartsAsync();
                }
            }
            catch (Exception ex)
            {
                App.Logging.Error($"[Dashboard.HandleMonitoringSignal] ERROR: {ex.Message}");
            }
        }

        private async Task UpdateMetricsAsync()
        {
            if (_mainViewModel == null)
            {
                App.Logging.Warn("[Dashboard.UpdateMetrics] _mainViewModel is NULL!");
                return;
            }

            try
            {
                var sample = _dashboardViewModel?.LatestMonitoringSample ?? _mainViewModel?.LatestMonitoringSample;

                if (sample == null)
                {
                    ShowNoDataPlaceholders();
                    return;
                }

                _showingNoDataPlaceholders = false;

                // Add to history queues for real-time sparklines
                _cpuTempHistory.Enqueue(sample.CpuTemperatureC);
                _gpuTempHistory.Enqueue(sample.GpuTemperatureC);
                if (_cpuTempHistory.Count > 60) _cpuTempHistory.Dequeue();
                if (_gpuTempHistory.Count > 60) _gpuTempHistory.Dequeue();

                // Calculate power consumption (improved estimation)
                double estimatedPower = CalculatePowerConsumption(sample);
                _powerHistory.Enqueue(estimatedPower);
                if (_powerHistory.Count > 60) _powerHistory.Dequeue();

                // Update power consumption with trend
                if (PowerConsumptionValue != null) PowerConsumptionValue.Text = estimatedPower.ToString("F1");
                double powerTrend = _powerHistory.Count > 1 ? estimatedPower - _previousPower : 0;
                if (PowerConsumptionTrend != null)
                {
                    PowerConsumptionTrend.Text = GetTrendIndicator(powerTrend);
                    PowerConsumptionTrend.Foreground = GetTrendBrush(powerTrend);
                }
                _previousPower = estimatedPower;

                // Update battery capacity health using real WMI capacity data when available.
                // Do not fall back to 100%; that confuses charge-limit users because an 80%
                // charge cap is separate from battery wear/capacity health.
                var batteryHealth = await GetBatteryHealthPercentAsync();
                var hasBatteryHealth = !double.IsNaN(batteryHealth);
                if (BatteryHealthValue != null) BatteryHealthValue.Text = hasBatteryHealth ? batteryHealth.ToString("F0") : "--";
                if (BatteryHealthStatus != null)
                {
                    if (!hasBatteryHealth)
                    {
                        BatteryHealthStatus.Text = Strings.HardwareMonitoringDashboard_BatteryCapacityUnavailable;
                        BatteryHealthStatus.Foreground = Brushes.Gray;
                    }
                    else if (batteryHealth >= 80)
                    {
                        BatteryHealthStatus.Text = Strings.Dashboard_BatteryHealthGood;
                        BatteryHealthStatus.Foreground = Brushes.LimeGreen;
                    }
                    else if (batteryHealth >= 50)
                    {
                        BatteryHealthStatus.Text = Strings.Dashboard_BatteryHealthFair;
                        BatteryHealthStatus.Foreground = Brushes.Orange;
                    }
                    else
                    {
                        BatteryHealthStatus.Text = Strings.Dashboard_BatteryHealthReplace;
                        BatteryHealthStatus.Foreground = Brushes.Red;
                    }
                }

                // Show the latest accepted sensor reading. Fan curve control owns any
                // intentional smoothing separately so dashboard/General stay live.
                double cpuTemp = sample.CpuTemperatureC;
                double gpuTemp = sample.GpuTemperatureC;

                if (CpuTempValue != null)
                {
                    CpuTempValue.Text = sample.CpuTemperatureState switch
                    {
                        TelemetryDataState.Unavailable => "--",
                        TelemetryDataState.Invalid => "Invalid",
                        _ => cpuTemp.ToString("F0")
                    };
                    AnimateMetricIfCritical(CpuTempValue, sample.CpuTemperatureState == TelemetryDataState.Valid && cpuTemp > 85);
                }
                if (CpuTempStatus != null)
                {
                    var cpuStatus = sample.CpuTemperatureState switch
                    {
                        TelemetryDataState.Unavailable => Strings.HardwareMonitoringDashboard_StateUnavailable,
                        TelemetryDataState.Stale => "Stale",
                        TelemetryDataState.Invalid => "Invalid",
                        _ => GetTemperatureStatus(cpuTemp)
                    };
                    CpuTempStatus.Text = cpuStatus;
                    CpuTempStatus.Foreground = sample.CpuTemperatureState switch
                    {
                        TelemetryDataState.Unavailable => Brushes.Gray,
                        TelemetryDataState.Stale => Brushes.Orange,
                        TelemetryDataState.Invalid => Brushes.Red,
                        _ => GetTemperatureBrush(cpuTemp)
                    };
                }

                if (GpuTempValue != null)
                {
                    GpuTempValue.Text = sample.GpuTemperatureState switch
                    {
                        TelemetryDataState.Inactive => Strings.HardwareMonitoringDashboard_StateInactive,
                        TelemetryDataState.Unavailable => "--",
                        TelemetryDataState.Invalid => "Invalid",
                        _ => gpuTemp.ToString("F0")
                    };
                    AnimateMetricIfCritical(GpuTempValue, sample.GpuTemperatureState == TelemetryDataState.Valid && gpuTemp > 85);
                }
                if (GpuTempStatus != null)
                {
                    var gpuStatus = sample.GpuTemperatureState switch
                    {
                        TelemetryDataState.Inactive => Strings.HardwareMonitoringDashboard_StateInactive,
                        TelemetryDataState.Unavailable => Strings.HardwareMonitoringDashboard_StateUnavailable,
                        TelemetryDataState.Stale => "Stale",
                        TelemetryDataState.Invalid => "Invalid",
                        _ => GetTemperatureStatus(gpuTemp)
                    };
                    GpuTempStatus.Text = gpuStatus;
                    GpuTempStatus.Foreground = sample.GpuTemperatureState switch
                    {
                        TelemetryDataState.Inactive => Brushes.Gray,
                        TelemetryDataState.Unavailable => Brushes.Gray,
                        TelemetryDataState.Stale => Brushes.Orange,
                        TelemetryDataState.Invalid => Brushes.Red,
                        _ => GetTemperatureBrush(gpuTemp)
                    };
                }

                // CPU/GPU Load indicators - with null safety
                var cpuLoadStr = sample.CpuLoadPercent.ToString("F0");
                var gpuLoadStr = sample.GpuLoadPercent.ToString("F0");
                
                if (CpuLoadValue != null) CpuLoadValue.Text = cpuLoadStr;
                if (GpuLoadValue != null) GpuLoadValue.Text = gpuLoadStr;
                
                var avgCpuClockStr = (sample.CpuCoreClocksMhz?.Count > 0)
                    ? $"{sample.CpuCoreClocksMhz.Average():F0} MHz ({sample.CpuCoreClocksMhz.Count} cores)"
                    : "--";
                // Update progress bars
                if (CpuLoadBar != null) CpuLoadBar.Value = Math.Min(100, sample.CpuLoadPercent);
                if (GpuLoadBar != null) GpuLoadBar.Value = Math.Min(100, sample.GpuLoadPercent);

                // Clock speeds (if available)
                if (CpuClockValue != null)
                {
                    if (sample.CpuCoreClocksMhz != null && sample.CpuCoreClocksMhz.Count > 0)
                    {
                        int avgClock = (int)sample.CpuCoreClocksMhz.Average();
                        CpuClockValue.Text = $"{avgClock:F0}";
                    }
                    else
                    {
                        // No per-core clock data - show N/A
                        CpuClockValue.Text = "--";
                    }
                }

                // RAM usage - guard against divide by zero with null safety
                if (RamUsageValue != null && RamUsagePercent != null)
                {
                    if (sample.RamTotalGb > 0)
                    {
                        double ramUsagePercent = (sample.RamUsageGb / sample.RamTotalGb) * 100;
                        RamUsageValue.Text = $"{sample.RamUsageGb:F1}";
                        RamUsagePercent.Text = ramUsagePercent.ToString("F0");
                    }
                    else
                    {
                        RamUsageValue.Text = "--";
                        RamUsagePercent.Text = "--";
                    }
                }

                // Update efficiency metrics with state-aware temperature averaging.
                double workload = Math.Min(100, (sample.CpuLoadPercent + sample.GpuLoadPercent) / 2);
                double avgTemp = ComputeAverageTemperature(sample);
                double efficiency = CalculateEfficiency(workload, avgTemp);
                
                if (PowerEfficiencyValue != null) PowerEfficiencyValue.Text = efficiency.ToString("F1");
                if (PowerEfficiencyRating != null)
                {
                    var efficiencyRating = GetEfficiencyRating(efficiency);
                    PowerEfficiencyRating.Text = efficiencyRating;
                    PowerEfficiencyRating.Foreground = GetEfficiencyBrush(efficiency);
                }

                // Battery wear. Both of these were constants: the cycle count was literally
                // "0" and the caption was literally "~3.0 years remaining", neither derived
                // from the machine. The cycle count is readable (root\wmi:BatteryCycleCount)
                // and is shown; remaining-life in years is not derivable from anything we
                // measure, so the caption now reports the capacities it actually has.
                var batteryInfo = BatteryInfoProvider.Get(App.Logging);
                if (BatteryCyclesValue != null)
                {
                    BatteryCyclesValue.Text = batteryInfo.CycleCount?.ToString() ?? "--";
                }
                if (BatteryLifeEstimate != null)
                {
                    BatteryLifeEstimate.Text =
                        batteryInfo.FullChargedCapacityMilliwattHours is int full &&
                        batteryInfo.DesignedCapacityMilliwattHours is int design
                            ? $"{full:N0} of {design:N0} mWh"
                            : batteryInfo.CycleCount == null
                                ? Strings.HardwareMonitoringDashboard_BatteryNotReported
                                : Strings.HardwareMonitoringDashboard_BatteryCapacityUnavailable;
                }

                if (ThermalStatusValue != null)
                {
                    ThermalStatusValue.Text = GetThermalStatus(avgTemp);
                    ThermalStatusValue.Foreground = GetTemperatureBrush(avgTemp);
                }
                if (ThermalEfficiency != null) ThermalEfficiency.Text = string.Format(Strings.Monitor_FanEfficientFormat, CalculateFanEfficiency(sample).ToString("F0"));


            }
            catch (Exception ex)
            {
                App.Logging.Error($"[Dashboard.UpdateMetrics] ERROR: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private void ShowNoDataPlaceholders()
        {
            if (!_showingNoDataPlaceholders)
            {
                App.Logging.Debug("[Dashboard] No telemetry sample available - showing placeholders");
                _showingNoDataPlaceholders = true;
            }
            if (PowerConsumptionValue != null) PowerConsumptionValue.Text = "--";
            if (PowerConsumptionTrend != null) PowerConsumptionTrend.Text = Strings.DashboardChart_NoData;
            if (BatteryHealthValue != null) BatteryHealthValue.Text = "--";
            if (BatteryHealthStatus != null) BatteryHealthStatus.Text = Strings.HardwareMonitoringDashboard_BatteryCapacityUnavailable;
            if (CpuTempValue != null) CpuTempValue.Text = "--";
            if (CpuTempStatus != null) CpuTempStatus.Text = Strings.DashboardChart_NoData;
            if (GpuTempValue != null) GpuTempValue.Text = "--";
            if (GpuTempStatus != null) GpuTempStatus.Text = Strings.DashboardChart_NoData;
            if (PowerEfficiencyValue != null) PowerEfficiencyValue.Text = "--";
            if (PowerEfficiencyRating != null) PowerEfficiencyRating.Text = Strings.Dashboard_Unknown;
            if (BatteryCyclesValue != null) BatteryCyclesValue.Text = "--";
            if (BatteryLifeEstimate != null) BatteryLifeEstimate.Text = Strings.DashboardChart_NoData;
            if (ThermalStatusValue != null) ThermalStatusValue.Text = Strings.Dashboard_Unknown;
            if (ThermalEfficiency != null) ThermalEfficiency.Text = Strings.DashboardChart_NoData;
            
            // System Activity fields
            if (CpuLoadValue != null) CpuLoadValue.Text = "--";
            if (GpuLoadValue != null) GpuLoadValue.Text = "--";
            if (CpuClockValue != null) CpuClockValue.Text = "--";
            if (RamUsageValue != null) RamUsageValue.Text = "--";
            if (RamUsagePercent != null) RamUsagePercent.Text = "--";
        }

        // GitHub #177: the tile used a load-based estimate with a 15 W baseline while the history chart used
        // measured CPU + GPU power, so the two never agreed. Both use the measured value now.
        private static double CalculatePowerConsumption(MonitoringSample sample) =>
            HardwareMonitoringService.CalculateMeasuredPowerConsumption(sample);

        private static double ComputeAverageTemperature(MonitoringSample sample)
        {
            var values = new List<double>(2);

            if (sample.CpuTemperatureState == TelemetryDataState.Valid && sample.CpuTemperatureC > 0)
            {
                values.Add(sample.CpuTemperatureC);
            }

            if (sample.GpuTemperatureState == TelemetryDataState.Valid && sample.GpuTemperatureC > 0)
            {
                values.Add(sample.GpuTemperatureC);
            }

            if (values.Count == 0)
            {
                return 0;
            }

            return values.Average();
        }

        /// <summary>
        /// Gets real battery health percentage by comparing FullChargeCapacity to DesignCapacity.
        /// Uses WMI BatteryStaticData for DesignCapacity and BatteryFullChargedCapacity for current capacity.
        /// Caches result for 5 minutes to avoid excessive WMI queries.
        /// </summary>
        /// <summary>
        /// Battery capacity health, or <see cref="double.NaN"/> when the pack does not report
        /// both capacities. Delegates to <see cref="BatteryInfoProvider"/> so the dashboard and
        /// the monitoring service read the same numbers from the same place - they used to run
        /// separate copies of these WMI queries, which is how the cycle count came to be
        /// hardcoded in one of them.
        /// </summary>
        private async Task<double> GetBatteryHealthPercentAsync()
        {
            if (_lastBatteryHealthCheck > DateTime.MinValue && (DateTime.Now - _lastBatteryHealthCheck).TotalMinutes < 5)
            {
                return _cachedBatteryHealth;
            }

            // Off the UI thread: BatteryInfoProvider is synchronous WMI, and a cold call has
            // to wait on the battery class driver.
            return await Task.Run(() =>
            {
                var info = BatteryInfoProvider.Get(App.Logging);
                _cachedBatteryHealth = info.HealthPercent ?? double.NaN;
                _lastBatteryHealthCheck = DateTime.Now;
                return _cachedBatteryHealth;
            });
        }

        private double CalculateEfficiency(double workload, double avgTemp)
        {
            // Efficiency = workload vs temperature ratio (higher workload at lower temp = better)
            if (avgTemp < 50) return 95.0;
            if (avgTemp < 60) return 90.0 - (workload * 0.1);
            if (avgTemp < 70) return 85.0 - (workload * 0.15);
            if (avgTemp < 80) return 75.0 - (workload * 0.2);
            return Math.Max(50.0, 70.0 - (workload * 0.25));
        }

        private double CalculateFanEfficiency(MonitoringSample sample)
        {
            // Fan efficiency based on cooling performance
            double avgTemp = ComputeAverageTemperature(sample);
            if (avgTemp <= 0) return 0;
            if (avgTemp < 50) return 95.0;
            if (avgTemp < 65) return 85.0;
            if (avgTemp < 75) return 75.0;
            if (avgTemp < 85) return 65.0;
            return 50.0;
        }

        // Marks a TextBlock whose Foreground already has the critical pulse animation
        // running, so repeated calls while a value stays critical don't tear down and
        // recreate the brush/animation on every telemetry tick (was previously compared
        // against the static Brushes.Red singleton, which a freshly-allocated
        // SolidColorBrush can never reference-equal, so the check never actually skipped).
        private static readonly object CriticalAnimationTag = new();

        private void AnimateMetricIfCritical(TextBlock? textBlock, bool isCritical)
        {
            if (textBlock == null) return;

            try
            {
                if (isCritical)
                {
                    if (ReferenceEquals(textBlock.Tag, CriticalAnimationTag))
                    {
                        return; // Already pulsing for this critical streak - don't restart.
                    }

                    // Pulse animation for critical values
                    var animation = new ColorAnimation
                    {
                        From = Colors.OrangeRed,
                        To = Colors.Red,
                        Duration = TimeSpan.FromSeconds(0.5),
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    var brush = new SolidColorBrush();
                    textBlock.Foreground = brush;
                    brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
                    textBlock.Tag = CriticalAnimationTag;
                }
                else
                {
                    if (ReferenceEquals(textBlock.Tag, CriticalAnimationTag))
                    {
                        textBlock.Tag = null;
                    }

                    // Use a fallback color if AccentColor resource is not available
                    var accentColor = Application.Current?.Resources["AccentColor"];
                    if (accentColor is Color color)
                    {
                        textBlock.Foreground = new SolidColorBrush(color);
                    }
                    else
                    {
                        textBlock.Foreground = new SolidColorBrush(Colors.DeepSkyBlue);
                    }
                }
            }
            catch (Exception ex)
            {
                // Failsafe - just log and set a default color
                App.Logging.Debug($"[Dashboard] AnimateMetricIfCritical failed: {ex.Message}");
                textBlock.Foreground = new SolidColorBrush(Colors.White);
            }
        }

        private Brush GetTrendBrush(double trend)
        {
            if (Math.Abs(trend) < 0.1) return ChartMutedTextBrush;
            return trend > 0 ? ChartTempBrush : ChartBatteryBrush;
        }

        private Brush GetTemperatureBrush(double temperature)
        {
            if (temperature < 60) return ChartBatteryBrush;
            if (temperature < 75) return ChartPowerBrush;
            if (temperature < 85) return ChartCautionBrush;
            return ChartTempBrush;
        }

        private Brush GetEfficiencyBrush(double efficiency)
        {
            if (efficiency >= 85) return ChartBatteryBrush;
            if (efficiency >= 75) return ChartPowerBrush;
            if (efficiency >= 65) return ChartCautionBrush;
            return ChartTempBrush;
        }

        private async Task CheckForAlertsAsync()
        {
            if (_mainViewModel?.HardwareMonitoringService == null) return;

            try
            {
                var alerts = await _mainViewModel.HardwareMonitoringService.GetActiveAlertsAsync();

                _alerts.Clear();
                foreach (var alert in alerts)
                {
                    _alerts.Add(AlertDisplay.Localize(alert));
                }

                NoAlertsText.Visibility = _alerts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                AlertsListBox.Visibility = _alerts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                App.Logging.Warn($"HardwareMonitoringDashboard: Error checking alerts: {ex.Message}");
            }
        }

        private string GetTrendIndicator(double trend)
        {
            if (Math.Abs(trend) < 0.1) return Strings.HardwareMonitoringDashboard_TrendStable;
            if (trend > 0) return $"+{trend:F1}W";
            return $"{trend:F1}W";
        }

        private string GetBatteryHealthStatus(double percentage)
        {
            if (percentage >= 90) return Strings.Monitor_QualityExcellent;
            if (percentage >= 80) return Strings.Monitor_QualityGood;
            if (percentage >= 70) return Strings.Monitor_QualityFair;
            return Strings.Monitor_QualityPoor;
        }

        private string GetTemperatureStatus(double temperature)
        {
            if (temperature < 60) return Strings.Monitor_TempNormal;
            if (temperature < 80) return Strings.Monitor_TempWarm;
            if (temperature < 90) return Strings.Monitor_TempHot;
            return Strings.Monitor_TempCritical;
        }

        private string GetEfficiencyRating(double efficiency)
        {
            if (efficiency >= 85) return Strings.Monitor_QualityExcellent;
            if (efficiency >= 75) return Strings.Monitor_QualityGood;
            if (efficiency >= 65) return Strings.Monitor_QualityFair;
            return Strings.Monitor_QualityPoor;
        }

        private string GetThermalStatus(double avgTemp)
        {
            if (avgTemp < 50) return Strings.Monitor_ThermalCool;
            if (avgTemp < 65) return Strings.Monitor_ThermalOptimal;
            if (avgTemp < 80) return Strings.Monitor_TempWarm;
            return Strings.Monitor_TempHot;
        }

        private async Task RefreshAllChartsAsync()
        {
            if (_mainViewModel?.HardwareMonitoringService == null) return;

            try
            {
                // Get data for all chart types
                var powerData = (await _mainViewModel.HardwareMonitoringService.GetHistoricalDataAsync(ChartType.PowerConsumption, TimeSpan.FromHours(1))).ToList();
                var tempData = (await _mainViewModel.HardwareMonitoringService.GetHistoricalDataAsync(ChartType.Temperature, TimeSpan.FromHours(1))).ToList();
                var batteryData = (await _mainViewModel.HardwareMonitoringService.GetHistoricalDataAsync(ChartType.BatteryHealth, TimeSpan.FromHours(1))).ToList();
                var fanData = (await _mainViewModel.HardwareMonitoringService.GetHistoricalDataAsync(ChartType.FanSpeeds, TimeSpan.FromHours(1))).ToList();

                // Draw each chart
                DrawChartOnCanvas(PowerChartCanvas, PowerChartStats, powerData, ChartPowerBrush, "W");
                DrawChartOnCanvas(TempChartCanvas, TempChartStats, tempData, ChartTempBrush, "C");
                DrawChartOnCanvas(BatteryChartCanvas, BatteryChartStats, batteryData, ChartBatteryBrush, "%");
                DrawChartOnCanvas(FanChartCanvas, FanChartStats, fanData, ChartFanBrush, "RPM");
            }
            catch (Exception ex)
            {
                App.Logging.Warn($"HardwareMonitoringDashboard: Error refreshing charts: {ex.Message}");
            }
        }

        private void DrawChartOnCanvas(Canvas canvas, TextBlock statsBlock, List<HistoricalDataPoint> data, SolidColorBrush lineColor, string unit)
        {
            canvas.Children.Clear();

            if (data.Count < 2)
            {
                var noData = new TextBlock
                {
                    Text = Strings.DashboardChart_Collecting,
                    Foreground = ChartMutedTextBrush,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold
                };
                var emptyStateHeight = canvas.Height > 0 ? canvas.Height : 150;
                var emptyStateWidth = canvas.ActualWidth > 50 ? canvas.ActualWidth : 280;
                Canvas.SetLeft(noData, Math.Max(12, emptyStateWidth / 2 - 60));
                Canvas.SetTop(noData, emptyStateHeight / 2 - 10);
                canvas.Children.Add(noData);
                statsBlock.Text = Strings.DashboardChart_WaitingForData;
                statsBlock.Foreground = ChartMutedTextBrush;
                return;
            }

            var height = canvas.Height > 0 ? canvas.Height : 150;
            var width = canvas.ActualWidth > 50 ? canvas.ActualWidth : 280;

            var minValue = data.Min(p => p.Value);
            var maxValue = data.Max(p => p.Value);
            var dataMin = minValue;
            var dataMax = maxValue;
            var valueRange = maxValue - minValue;
            if (valueRange < 1) valueRange = 1;

            // Add padding to min/max for better visualization
            var padding = valueRange * 0.1;
            minValue -= padding;
            maxValue += padding;
            valueRange = maxValue - minValue;

            // Draw grid lines with labels
            for (int i = 0; i <= 4; i++)
            {
                var y = (i * height / 4);
                var line = new Line
                {
                    X1 = 0, Y1 = y, X2 = width, Y2 = y,
                    Stroke = ChartGridBrush,
                    StrokeThickness = 0.5,
                    StrokeDashArray = ChartGridDash
                };
                canvas.Children.Add(line);

                // Add value labels on the left
                var value = maxValue - (i * valueRange / 4);
                var label = new TextBlock
                {
                    Text = $"{value:F0}",
                    Foreground = ChartLabelBrush,
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold
                };
                Canvas.SetLeft(label, 5);
                Canvas.SetTop(label, y - 8);
                canvas.Children.Add(label);
            }

            // Draw filled area under the line first
            var polygon = new Polygon
            {
                Fill = new SolidColorBrush(Color.FromArgb(34, lineColor.Color.R, lineColor.Color.G, lineColor.Color.B)),
                Stroke = null
            };
            polygon.Points.Add(new Point(0, height));

            // Draw the main line with glow effect
            var polyline = new Polyline
            {
                Stroke = lineColor,
                StrokeThickness = 2.5,
                StrokeLineJoin = PenLineJoin.Round,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = lineColor.Color,
                    BlurRadius = 7,
                    ShadowDepth = 0,
                    Opacity = 0.5
                }
            };

            for (int i = 0; i < data.Count; i++)
            {
                var x = (i / (double)(data.Count - 1)) * width;
                var y = height - ((data[i].Value - minValue) / valueRange) * height;
                var point = new Point(x, Math.Max(2, Math.Min(height - 2, y)));
                polyline.Points.Add(point);
                polygon.Points.Add(point);
            }
            
            polygon.Points.Add(new Point(width, height));
            canvas.Children.Add(polygon);
            canvas.Children.Add(polyline);

            // Add data point markers for recent values
            if (data.Count > 0)
            {
                var lastPoint = polyline.Points[polyline.Points.Count - 1];
                var marker = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = lineColor,
                    Stroke = ChartMarkerStrokeBrush,
                    StrokeThickness = 2
                };
                Canvas.SetLeft(marker, lastPoint.X - 3);
                Canvas.SetTop(marker, lastPoint.Y - 3);
                canvas.Children.Add(marker);

                // Add current value label
                var currentValue = data[data.Count - 1].Value;
                var valueLabel = new TextBlock
                {
                    Text = $"{currentValue:F1} {unit}",
                    Foreground = ChartMarkerStrokeBrush,
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Background = ChartValueLabelBackgroundBrush,
                    Padding = new Thickness(6, 2, 6, 2)
                };
                Canvas.SetLeft(valueLabel, Math.Min(width - 80, lastPoint.X + 10));
                Canvas.SetTop(valueLabel, Math.Max(0, lastPoint.Y - 12));
                canvas.Children.Add(valueLabel);
            }

            // Enhanced stats with more information
            var avgValue = data.Average(p => p.Value);
            var trend = data.Count > 10 ? data[data.Count - 1].Value - data[data.Count - 10].Value : 0;
            var trendLabel = Math.Abs(trend) < 0.1 ? Strings.Monitor_TrendFlat : trend > 0 ? Strings.Monitor_TrendUp : Strings.Monitor_TrendDown;
            
            // Upstream #177: the range shows the recorded values (before the axis padding).
            statsBlock.Text = string.Format(Strings.HardwareMonitoringDashboard_StatsFormat, dataMin.ToString("F1"), dataMax.ToString("F1"), avgValue.ToString("F1"), data.Count, unit, trendLabel, trend.ToString("+0.0;-0.0;0.0"));
            statsBlock.Foreground = ChartMutedTextBrush;
        }

        private async void RefreshDataButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await UpdateMetricsAsync();
                await CheckForAlertsAsync();
                await RefreshAllChartsAsync();
            }
            catch (Exception ex)
            {
                App.Logging.Error($"[Dashboard.RefreshData] Failed: {ex.Message}", ex);
            }
        }

        private async void ExportDataButton_Click(object sender, RoutedEventArgs e)
        {
            if (_mainViewModel?.HardwareMonitoringService == null) return;

            try
            {
                var exportData = await _mainViewModel.HardwareMonitoringService.ExportMonitoringDataAsync();
                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "JSON files (*.json)|*.json|CSV files (*.csv)|*.csv",
                    DefaultExt = "json",
                    FileName = $"hardware_monitoring_{DateTime.Now:yyyyMMdd_HHmmss}"
                };

                if (saveDialog.ShowDialog() == true)
                {
                    await System.IO.File.WriteAllTextAsync(saveDialog.FileName, exportData);
                    MessageBox.Show(Strings.DashboardChart_ExportSuccess, Strings.DashboardChart_ExportCompleteTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(string.Format(Strings.DiagnosticExport_ExportFailedFormat, ex.Message), Strings.DiagnosticExport_ExportErrorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string GetChartTitle(ChartType chartType)
        {
            return chartType switch
            {
                ChartType.PowerConsumption => Strings.DashboardChart_PowerTitle,
                ChartType.BatteryHealth => Strings.DashboardChart_BatteryTitle,
                ChartType.Temperature => Strings.DashboardChart_TempTitle,
                ChartType.FanSpeeds => Strings.DashboardChart_FanTitle,
                _ => Strings.DashboardChart_HistoryTitle
            };
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
