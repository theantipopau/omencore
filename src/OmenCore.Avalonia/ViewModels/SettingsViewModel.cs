using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmenCore.Avalonia.Services;
using OmenCore.Linux.Desktop;
using System.Reflection;
using System.Runtime.InteropServices;

namespace OmenCore.Avalonia.ViewModels;

/// <summary>
/// Settings ViewModel for application configuration.
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    /// <summary>Read by Program before Avalonia starts, so a change needs a restart of the GUI.</summary>
    internal const string UiScaleKey = "ui_scale_percent";

    private readonly IConfigurationService _configService;

    [ObservableProperty]
    private bool _startMinimized;

    [ObservableProperty]
    private bool _darkTheme = true;

    [ObservableProperty]
    private int _pollingInterval = 1000;

    [ObservableProperty]
    private bool _autoApplyProfile = true;

    [ObservableProperty]
    private string _defaultPerformanceMode = "Balanced";

    [ObservableProperty]
    private bool _startWithSystem;

    [ObservableProperty]
    private bool _showNotifications = true;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _version = "unknown";
    
    [ObservableProperty]
    private bool _batteryAwareFans = true;
    
    [ObservableProperty]
    private int _batterySpeedReduction = 20;

    [ObservableProperty]
    private int _uiScalePercent = 100;

    public int[] UiScaleOptions { get; } = { 100, 125, 150, 160, 175, 200, 250 };
    public string[] PerformanceModes { get; } = { "Quiet", "Balanced", "Performance" };
    public int[] PollingIntervals { get; } = { 500, 1000, 2000, 5000 };
    public int[] BatteryReductionOptions { get; } = { 10, 15, 20, 25, 30 };

    public SettingsViewModel(IConfigurationService configService)
    {
        _configService = configService;
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version != null)
        {
            Version = $"{version.Major}.{version.Minor}.{version.Build}";
        }
        LoadSettings();
    }

    private void LoadSettings()
    {
        StartMinimized = _configService.Get<bool>("start_minimized");
        DarkTheme = _configService.Get<bool>("dark_theme");
        PollingInterval = _configService.Get<int>("polling_interval_ms");
        AutoApplyProfile = _configService.Get<bool>("auto_apply_profile");
        DefaultPerformanceMode = _configService.Get<string>("default_performance_mode") ?? "Balanced";
        StartWithSystem = _configService.Get<bool>("start_with_system");
        ShowNotifications = _configService.Get<bool>("show_notifications");
        BatteryAwareFans = _configService.Get<bool>("battery_aware_fans");
        BatterySpeedReduction = _configService.Get<int>("battery_speed_reduction");
        
        UiScalePercent = _configService.Get<int>(UiScaleKey);
        if (UiScalePercent == 0)
            UiScalePercent = 100;
        if (PollingInterval == 0)
            PollingInterval = 1000;
        if (BatterySpeedReduction == 0)
            BatterySpeedReduction = 20;
    }

    [RelayCommand]
    private async Task SaveSettings()
    {
        try
        {
            _configService.Set("start_minimized", StartMinimized);
            _configService.Set("dark_theme", DarkTheme);
            _configService.Set("polling_interval_ms", PollingInterval);
            _configService.Set("auto_apply_profile", AutoApplyProfile);
            _configService.Set("default_performance_mode", DefaultPerformanceMode);
            _configService.Set("start_with_system", StartWithSystem);
            _configService.Set("show_notifications", ShowNotifications);
            _configService.Set("battery_aware_fans", BatteryAwareFans);
            _configService.Set("battery_speed_reduction", BatterySpeedReduction);
            _configService.Set(UiScaleKey, UiScalePercent);
            
            await _configService.SaveAsync();
            StatusMessage = "Settings saved successfully";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to save: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        StartMinimized = false;
        DarkTheme = true;
        PollingInterval = 1000;
        AutoApplyProfile = true;
        DefaultPerformanceMode = "Balanced";
        StartWithSystem = false;
        ShowNotifications = true;
        BatteryAwareFans = true;
        BatterySpeedReduction = 20;
        UiScalePercent = 100;
        
        _ = SaveSettings();
        StatusMessage = "Settings reset to defaults";
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        var configDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(configDir))
        {
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        var omenConfigDir = Path.Combine(configDir, "omencore");

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (!LinuxDesktopLauncher.TryOpenPath(omenConfigDir, out var reason))
                {
                    StatusMessage = string.IsNullOrWhiteSpace(reason)
                        ? $"Config folder: {omenConfigDir}"
                        : $"Config folder: {omenConfigDir} ({reason})";
                }

                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = omenConfigDir,
                UseShellExecute = true
            });
        }
        catch
        {
            StatusMessage = $"Config folder: {omenConfigDir}";
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        // Reload settings to discard any unsaved changes
        LoadSettings();
        StatusMessage = "Changes discarded";
    }

    [RelayCommand]
    private void OpenGitHub()
    {
        OpenUrl("https://github.com/theantipopau/omencore");
    }
    
    private void OpenUrl(string url)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (!LinuxDesktopLauncher.TryOpenUrl(url, out var reason))
            {
                StatusMessage = string.IsNullOrWhiteSpace(reason)
                    ? "Unable to open browser automatically."
                    : reason;
            }

            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            StatusMessage = "Unable to open browser automatically.";
        }
    }

}
