using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using OmenCore.Localization;
using OmenCore.Models;
using OmenCore.Services;

namespace OmenCore.Utils
{
    /// <summary>
    /// Maps Core-side display names (RGB scenes, keyboard presets) and audio visualization
    /// modes to localized strings. Data names stay canonical English so scene/profile
    /// persistence and lookups are unaffected; only what the UI shows is translated.
    /// </summary>
    public static class DisplayNames
    {
        /// <summary>Localized GPU switch mode name for the selector and restart prompt.</summary>
        /// <summary>Localized label for a built-in fan preset name; custom preset names pass through.</summary>
        public static string FanPresetName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return name ?? string.Empty;
            }

            if (FanModeNameResolver.IsAutoAlias(name)) return Strings.TrayIcon_ModeAuto;
            if (FanModeNameResolver.IsMaxAlias(name)) return Strings.TrayIcon_ModeMax;
            if (FanModeNameResolver.IsQuietAlias(name)) return Strings.TrayIcon_ModeQuiet;
            if (FanModeNameResolver.IsCustomAlias(name)) return Strings.TrayIcon_ModeCustom;

            // Built-in performance-flavoured presets (OEM presets, quick-popup curve names) still
            // need a Chinese label; Extreme keeps its own word so it does not read as "鎬ц兘".
            return name switch
            {
                "Extreme" => Strings.FanPreset_Extreme,
                "Performance" => Strings.FanPreset_Performance,
                "Turbo" => Strings.FanPreset_Performance,
                "Boost" => Strings.FanPreset_Performance,
                "Gaming" => Strings.FanPreset_Gaming,
                "Balanced" => Strings.FanPreset_Balanced,
                "Silent" => Strings.FanPreset_Silent,
                "Default" => Strings.FanPreset_Default,
                _ => name
            };
        }

        /// <summary>
        /// Localized label for a fan-verification error message. The Core service reports these as
        /// canonical English (they also feed logs/exports); the UI maps the known ones here.
        /// Unknown messages pass through unchanged.
        /// </summary>
        public static string FanVerificationError(string? message) => message switch
        {
            "Fan control is disabled on OMEN desktops" => Strings.FanDiag_ErrorDesktopBlocked,
            "No fan control backend available" => Strings.FanDiag_ErrorNoBackend,
            "WMI call returned false" => Strings.FanDiag_ErrorWmiFalse,
            _ => message ?? string.Empty
        };

        /// <summary>Localized label for a built-in performance mode name.</summary>
        public static string PerformanceModeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return name ?? string.Empty;
            }

            if (PerformanceModeNameResolver.IsQuietAlias(name)) return Strings.PerformanceMode_Quiet;
            if (PerformanceModeNameResolver.IsBalancedAlias(name)) return Strings.PerformanceMode_Balanced;
            if (PerformanceModeNameResolver.IsPerformanceAlias(name)) return Strings.PerformanceMode_Performance;
            return name;
        }

        /// <summary>
        /// Label for the Advanced page's active-mode badge. Built-in mode names map to their localized
        /// card names; the firmware "Default" state (#199: a saved mode was pre-selected but not applied
        /// at startup) keeps upstream's distinct word per culture instead of folding into Balanced;
        /// user-defined mode names pass through unchanged.
        /// </summary>
        public static string PerformanceModeIndicatorName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return name ?? string.Empty;
            }

            if (string.Equals(name.Trim(), "Default", StringComparison.OrdinalIgnoreCase))
            {
                return Strings.PerformanceMode_FirmwareDefault;
            }

            return PerformanceModeName(name);
        }

        /// <summary>
        /// Localized text for the model capability database Notes shown on the diagnostics page.
        /// The database and the diagnostics export keep the original English notes; only the copy
        /// displayed in the UI is mapped here. The four legacy notes use their existing keys; named
        /// profiles are matched by ProductId, and the dynamic family fallback by its prefix. Any
        /// note this mapper does not know is returned unchanged.
        /// </summary>
        public static string ModelNotes(string? productId, string? notes)
        {
            if (string.IsNullOrWhiteSpace(notes))
            {
                return notes ?? string.Empty;
            }

            if (notes == "Truly unrecognized model (no ProductId, name-pattern, or family match) - conservative defaults, most write-capable features hidden until this board is added to the database")
            {
                return Strings.DiagnosticsView_ModelNotesUnrecognized;
            }

            if (notes.StartsWith("Board named by other open-source HP control projects", StringComparison.Ordinal))
            {
                return Strings.DiagnosticsView_ModelNotesBoardUnverified;
            }

            if (notes.StartsWith("Board identity only: listed as a supported board", StringComparison.Ordinal))
            {
                return Strings.DiagnosticsView_ModelNotesBoardIdentityOnly;
            }

            if (notes == "2024 model - may have WMI quirks on older BIOS versions")
            {
                return Strings.DiagnosticsView_ModelNotesWmiQuirks2024;
            }

            if (notes.StartsWith("Family match only (no ProductId or WMI name-pattern match)", StringComparison.Ordinal))
            {
                return Strings.ModelNotes_FAMILY_FALLBACK;
            }

            return (productId ?? string.Empty).Trim().ToUpperInvariant() switch
            {
                "17CK2" => Strings.ModelNotes_17CK2,
                "8574" => Strings.ModelNotes_8574,
                "8600" => Strings.ModelNotes_8600,
                "8603" => Strings.ModelNotes_8603,
                "8786" => Strings.ModelNotes_8786,
                "8787" => Strings.ModelNotes_8787,
                "878A" => Strings.ModelNotes_878A,
                "878C" => Strings.ModelNotes_878C,
                "88D1" => Strings.ModelNotes_88D1,
                "88D2" => Strings.ModelNotes_88D2,
                "88D9" => Strings.ModelNotes_88D9,
                "88DA" => Strings.ModelNotes_88D9,
                "88EB" => Strings.ModelNotes_88EB,
                "88EC" => Strings.ModelNotes_88EC,
                "88ED" => Strings.ModelNotes_88ED,
                "88EE" => Strings.ModelNotes_88EE,
                "88F4" => Strings.ModelNotes_88F4,
                "88F7" => Strings.ModelNotes_88F7,
                "88F8" => Strings.ModelNotes_88F8,
                "8902" => Strings.ModelNotes_8902,
                "8912" => Strings.ModelNotes_8912,
                "8A13" => Strings.ModelNotes_8A13,
                "8A14" => Strings.ModelNotes_8A14,
                "8A18" => Strings.ModelNotes_8A18,
                "8A25" => Strings.ModelNotes_8A25,
                "8A26" => Strings.ModelNotes_8A26,
                "8A3C" => Strings.ModelNotes_8A3C,
                "8A3E" => Strings.ModelNotes_8A3E,
                "8A43" => Strings.ModelNotes_8A43,
                "8A44" => Strings.ModelNotes_8A44,
                "8A4D" => Strings.ModelNotes_8A4D,
                "8BA9" => Strings.ModelNotes_8BA9,
                "8BAB" => Strings.ModelNotes_8BAB,
                "8BAC" => Strings.ModelNotes_8BAC,
                "8BAD" => Strings.ModelNotes_8BAD,
                "8BB1" => Strings.ModelNotes_8BB1,
                "8BB1-VICTUS15" => Strings.ModelNotes_8BB1_VICTUS15,
                "8BBE" => Strings.ModelNotes_8BBE,
                "8BC2" => Strings.ModelNotes_8BC2,
                "8BC8" => Strings.ModelNotes_8BC8,
                "8BCA-AMD" => Strings.ModelNotes_8BCA_AMD,
                "8BCD" => Strings.ModelNotes_8BCD,
                "8BD4" => Strings.ModelNotes_8BD4,
                "8C2D" => Strings.ModelNotes_8C2D,
                "8C2F" => Strings.ModelNotes_8C2F,
                "8C30" => Strings.ModelNotes_8C30,
                "8C3A" => Strings.ModelNotes_8C3A,
                "8C3B" => Strings.ModelNotes_8C3A,
                "8C3F" => Strings.ModelNotes_8C3F,
                "8C58" => Strings.ModelNotes_8C58,
                "8C76" => Strings.ModelNotes_8C76,
                "8C77" => Strings.ModelNotes_8C77,
                "8C9C" => Strings.ModelNotes_8C9C,
                "8C9D" => Strings.ModelNotes_8C9D,
                "8CC0" => Strings.ModelNotes_8CC0,
                "8D24" => Strings.ModelNotes_8D24,
                "8D26" => Strings.ModelNotes_8D26,
                "8D2F" => Strings.ModelNotes_8D2F,
                "8D40" => Strings.ModelNotes_8D40,
                "8D41" => Strings.ModelNotes_8D41,
                "8D42" => Strings.ModelNotes_8D42,
                "8D87" => Strings.ModelNotes_8D87,
                "8DCD" => Strings.ModelNotes_8DCD,
                "8DD0" => Strings.ModelNotes_8DD0,
                "8DD2" => Strings.ModelNotes_8DD2,
                "8E10" => Strings.ModelNotes_8E10,
                "8E35" => Strings.ModelNotes_8E35,
                "8E41" => Strings.ModelNotes_8E41,
                "8E5E" => Strings.ModelNotes_8E5E,
                "8E5F" => Strings.ModelNotes_8E5F,
                "8E9A" => Strings.ModelNotes_8E9A,
                "8E9F" => Strings.ModelNotes_8E9F,
                "8EEC" => Strings.ModelNotes_8EEC,
                "8F1C" => Strings.ModelNotes_8F1C,
                "8F21" => Strings.ModelNotes_8F21,
                "8F5C" => Strings.ModelNotes_8F5C,
                "AK0003NR" => Strings.ModelNotes_AK0003NR,
                "AM0XXX_INTEL_2025_UNVERIFIED" => Strings.ModelNotes_AM0XXX_INTEL_2025_UNVERIFIED,
                "AM1XXX_UNVERIFIED" => Strings.ModelNotes_AM1XXX_UNVERIFIED,
                "DESKTOP-25L" => Strings.ModelNotes_DESKTOP_25L,
                "DESKTOP-30L" => Strings.ModelNotes_DESKTOP_30L,
                "DESKTOP-35L" => Strings.ModelNotes_DESKTOP_35L,
                "DESKTOP-40L" => Strings.ModelNotes_DESKTOP_40L,
                "DESKTOP-45L" => Strings.ModelNotes_DESKTOP_45L,
                "FAMILY_DESKTOP" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_LEGACY" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_OMEN16" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_OMEN17" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_OMEN2024PLUS" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_TRANSCEND" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FAMILY_VICTUS" => Strings.ModelNotes_FAMILY_FALLBACK,
                "FB1XXX_VICTUS15_UNVERIFIED" => Strings.ModelNotes_FB1XXX_VICTUS15_UNVERIFIED,
                "FB3XXX_VICTUS15" => Strings.ModelNotes_FB3XXX_VICTUS15,
                _ => notes,
            };
        }

        public static string GpuSwitchName(GpuSwitchMode mode) => mode switch
        {
            GpuSwitchMode.Hybrid => Strings.GpuSwitch_ModeHybrid,
            GpuSwitchMode.Discrete => Strings.GpuSwitch_ModeDiscrete,
            GpuSwitchMode.Integrated => Strings.GpuSwitch_ModeIntegrated,
            _ => Strings.GpuSwitch_ModeUnknown
        };

        /// <summary>Localized fan name for diagnostic sentences and history rows.</summary>
        public static string FanDiagFanName(string? name) => name switch
        {
            "CPU" or "CPU Fan" => Strings.FanDiag_FanNameCpu,
            "GPU" or "GPU Fan" => Strings.FanDiag_FanNameGpu,
            "CPU Fan (est.)" => Strings.FanDiag_FanNameCpuEstimated,
            "GPU Fan (est.)" => Strings.FanDiag_FanNameGpuEstimated,
            _ => name ?? string.Empty
        };

        /// <summary>Localized RPM source name used in the diagnostic header.</summary>
        public static string FanDiagSource(string? source) => source switch
        {
            "EcDirect" => Strings.FanDiag_SourceEcDirect,
            "HardwareMonitor" => Strings.FanDiag_SourceHardwareMonitor,
            "Afterburner" => Strings.FanDiag_SourceAfterburner,
            "WmiBios" => Strings.FanDiag_SourceWmiBios,
            "Estimated" => Strings.FanDiag_SourceEstimated,
            "Unknown" => Strings.FanDiag_SourceUnknown,
            _ => source ?? string.Empty
        };

        /// <summary>Localizes Core's RpmDisplay sentence forms; unknown text passes through.</summary>
        public static string FanDiagRpm(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var m = Regex.Match(text, @"^~(\d+) RPM \(fan-level estimate\)$");
            if (m.Success) return string.Format(Strings.FanDiag_RpmEstimatedFormat, m.Groups[1].Value);
            m = Regex.Match(text, @"^firmware refused level (\d+)$");
            if (m.Success) return string.Format(Strings.FanDiag_RpmRefusedFormat, m.Groups[1].Value);
            if (text == "Physical RPM unavailable") return Strings.FanDiag_RpmUnavailable;
            m = Regex.Match(text, @"^(\d+) RPM \(source unverified\)$");
            if (m.Success) return string.Format(Strings.FanDiag_RpmUnverifiedFormat, m.Groups[1].Value);
            m = Regex.Match(text, @"^(\d+) RPM \(([^)]+)\)$");
            if (m.Success) return string.Format(Strings.FanDiag_RpmWithSourceFormat, m.Groups[1].Value, m.Groups[2].Value);
            return text;
        }

        /// <summary>Localized verification evidence token.</summary>
        public static string FanDiagEvidence(string? evidence) => evidence switch
        {
            null or "" or "None" => Strings.FanDiag_EvidenceNone,
            "RPM" => Strings.FanDiag_EvidenceRpm,
            "Level" => Strings.FanDiag_EvidenceLevel,
            "RPM+Level" => Strings.FanDiag_EvidenceRpmLevel,
            "FirmwareCeiling" => Strings.FanDiag_EvidenceFirmwareCeiling,
            _ => evidence
        };

        /// <summary>Localized verification score rating.</summary>
        public static string FanDiagRating(string? rating) => rating switch
        {
            "Excellent" => Strings.FanDiag_RatingExcellent,
            "Good" => Strings.FanDiag_RatingGood,
            "Fair" => Strings.FanDiag_RatingFair,
            "Poor" => Strings.FanDiag_RatingPoor,
            "Failed" => Strings.FanDiag_RatingFailed,
            _ => rating ?? string.Empty
        };

        /// <summary>Localizes the fixed diagnostic error sentences; dynamic detail stays as-is.</summary>
        public static string FanDiagError(string? error)
        {
            if (string.IsNullOrWhiteSpace(error)) return string.Empty;
            if (error == "No fan control backend available") return Strings.FanDiag_ErrNoBackend;
            if (error == "WMI call returned false") return Strings.FanDiag_ErrWmiFalse;
            if (error == "FanService call returned false") return Strings.FanDiag_ErrServiceFalse;
            var m = Regex.Match(error, @"^Fan verification remained inconclusive after (\d+) attempts: (.*)$", RegexOptions.Singleline);
            if (m.Success) return string.Format(Strings.FanDiag_ErrInconclusiveFormat, m.Groups[1].Value, m.Groups[2].Value);
            return error;
        }

        /// <summary>Localized automation trigger name.</summary>
        public static string AutomationTrigger(object? value) => value?.ToString() switch
        {
            "Time" => Strings.Trigger_Time,
            "Battery" => Strings.Trigger_Battery,
            "ACPower" => Strings.Trigger_AcPower,
            "Temperature" => Strings.Trigger_Temperature,
            "Idle" => Strings.Trigger_Idle,
            "Process" => Strings.Trigger_Process,
            "WiFiSSID" => Strings.Trigger_WifiSsid,
            "LidState" => Strings.Trigger_LidState,
            var s => s ?? string.Empty
        };

        /// <summary>
        /// Localized display for the stock name of a newly created rule. The name is persisted
        /// into config.json, so the stored value stays the canonical upstream English
        /// ("New automation rule" / "New Rule") and only the text shown in the editor is
        /// localized. Anything the user typed passes through untouched, and configs written in
        /// either form keep working (see <see cref="DefaultRuleNameToCanonical"/>).
        /// </summary>
        public static string DefaultRuleName(string? value, string? kind) => kind switch
        {
            "AutomationRule" when string.Equals(value, "New automation rule", StringComparison.Ordinal)
                => Strings.DefaultName_AutomationRule,
            "ScheduleRule" when string.Equals(value, "New Rule", StringComparison.Ordinal)
                => Strings.DefaultName_ScheduleRule,
            _ => value ?? string.Empty
        };

        /// <summary>
        /// Inverse of <see cref="DefaultRuleName"/>: while the editor still holds the localized
        /// stock name, persist the canonical English; otherwise keep exactly what the user typed
        /// (their own text is user data, like any other rule name).
        /// </summary>
        public static string DefaultRuleNameToCanonical(string? value, string? kind)
        {
            if (kind == "AutomationRule" && string.Equals(value, Strings.DefaultName_AutomationRule, StringComparison.Ordinal))
            {
                return "New automation rule";
            }

            if (kind == "ScheduleRule" && string.Equals(value, Strings.DefaultName_ScheduleRule, StringComparison.Ordinal))
            {
                return "New Rule";
            }

            return value ?? string.Empty;
        }

        /// <summary>Localizes automation rule validation messages; unknown text passes through.</summary>
        public static string AutomationError(string? error) => error switch
        {
            "Rule payload is missing." => Strings.Automation_ErrPayloadMissing,
            "Rule name is required." => Strings.Automation_ErrNameRequired,
            "At least one action is required." => Strings.Automation_ErrNeedsAction,
            "Time rules require both start and end time." => Strings.Automation_ErrTimeRange,
            "Battery rules require a threshold between 1 and 100." => Strings.Automation_ErrBatteryThreshold,
            "Battery rules require condition 'Below' or 'Above'." => Strings.Automation_ErrBatteryCondition,
            "AC power rules must specify connected or disconnected." => Strings.Automation_ErrAcState,
            "Temperature rules require a threshold between 1 and 110°C." => Strings.Automation_ErrTempThreshold,
            "Temperature rules require condition 'Above' or 'Below'." => Strings.Automation_ErrTempCondition,
            "Idle rules require a threshold between 1 and 999 minutes." => Strings.Automation_ErrIdleThreshold,
            "Process rules require an executable name." => Strings.Automation_ErrProcessName,
            "WiFi rules require an SSID." => Strings.Automation_ErrWifiSsid,
            "Lid state rules must specify open or closed." => Strings.Automation_ErrLidState,
            _ => error ?? string.Empty
        };

        /// <summary>Localized bloatware category name; unknown values pass through.</summary>
        public static string BloatwareCategory(object? value) => value?.ToString() switch
        {
            "OemSoftware" => Strings.BloatwareCategory_OemSoftware,
            "WindowsApps" => Strings.BloatwareCategory_WindowsApps,
            "Antivirus" => Strings.BloatwareCategory_Antivirus,
            "Games" => Strings.BloatwareCategory_Games,
            "Social" => Strings.BloatwareCategory_Social,
            "Communication" => Strings.BloatwareCategory_Communication,
            "Promotional" => Strings.BloatwareCategory_Promotional,
            "Telemetry" => Strings.BloatwareCategory_Telemetry,
            "Startup" => Strings.BloatwareCategory_Startup,
            "Unknown" or null => Strings.BloatwareCategory_Unknown,
            var s => s
        };

        /// <summary>Localized bloatware item type; unknown values pass through.</summary>
        public static string BloatwareType(object? value) => value?.ToString() switch
        {
            "AppxPackage" => Strings.BloatwareType_AppxPackage,
            "Win32App" => Strings.BloatwareType_Win32App,
            "StartupItem" => Strings.BloatwareType_StartupItem,
            "ScheduledTask" => Strings.BloatwareType_ScheduledTask,
            var s => s ?? string.Empty
        };

        /// <summary>Localized boost level name; unknown values pass through.</summary>
        public static string BoostLevel(string? level) => level switch
        {
            "Minimum" => Strings.GpuBoost_LevelMinimum,
            "Medium" => Strings.GpuBoost_LevelMedium,
            "Maximum" => Strings.GpuBoost_LevelMaximum,
            "Extended" => Strings.GpuBoost_LevelExtended,
            _ => level ?? string.Empty
        };

        /// <summary>
        /// Localized display names for settings dropdown tokens. The optional domain disambiguates
        /// values whose meaning differs per selector (Balanced as fan preset vs OSD density vs
        /// clean profile). Stored values stay canonical ("WmiBios", "TopRight", ...).
        /// </summary>
        public static string SettingsToken(string? token, string? domain = null) => domain switch
        {
            "FanPreset" => token switch
            {
                "" or null => Strings.Settings_NotSet,
                "Auto" => Strings.FanPreset_Auto,
                "Quiet" => Strings.FanPreset_Quiet,
                "Extreme" => Strings.FanPreset_Extreme,
                "Max" => Strings.FanPreset_Max,
                "Default" => Strings.FanPreset_Default,
                "Silent" => Strings.FanPreset_Silent,
                "Balanced" => Strings.FanPreset_Balanced,
                "Performance" => Strings.FanPreset_Performance,
                "Gaming" => Strings.FanPreset_Gaming,
                _ => token ?? string.Empty
            },
            "PerfMode" => token switch
            {
                "" or null => Strings.Settings_NotSet,
                "Silent" => Strings.PerfMode_Silent,
                "Balanced" => Strings.PerfMode_Balanced,
                "Performance" => Strings.PerfMode_Performance,
                "Turbo" => Strings.PerfMode_Turbo,
                "Comfort" => Strings.PerfMode_Comfort,
                "Quiet" => Strings.PerfMode_Quiet,
                _ => token ?? string.Empty
            },
            "MaxAutoReturn" => token switch
            {
                "Off" => Strings.MaxAutoReturn_Off,
                "Cooldown" => Strings.MaxAutoReturn_Cooldown,
                "Timer" => Strings.MaxAutoReturn_Timer,
                _ => token ?? string.Empty
            },
            "RgbSurface" => token switch
            {
                "Keyboard zones changed" => Strings.RgbSurface_KeyboardZones,
                "Per-key keys changed" => Strings.RgbSurface_PerKey,
                "Light bar changed" => Strings.RgbSurface_LightBar,
                "Single backlight changed" => Strings.RgbSurface_SingleBacklight,
                "Nothing changed" => Strings.RgbSurface_NothingChanged,
                "Different or unknown surface changed" => Strings.RgbSurface_Other,
                "Not recorded" => Strings.LightingViewModel_NotRecorded,
                _ => token ?? string.Empty
            },
            "KeyboardProfile" => token switch
            {
                "Default" => Strings.KeyboardProfile_Default,
                "Game Mode" => Strings.KeyboardProfile_GameMode,
                "Ambient" => Strings.KeyboardProfile_Ambient,
                "Custom 1" => Strings.KeyboardProfile_Custom1,
                "Custom 2" => Strings.KeyboardProfile_Custom2,
                _ => token ?? string.Empty
            },
            "Peripheral" => token switch
            {
                "Default" => Strings.Peripheral_Default,
                "RGB Wave" => Strings.Peripheral_RgbWave,
                "Static Blue" => Strings.Peripheral_StaticBlue,
                "Breathing" => Strings.Peripheral_Breathing,
                "Reactive" => Strings.Peripheral_Reactive,
                _ => token ?? string.Empty
            },
            "CleanProfile" => token switch
            {
                "Aggressive" => Strings.CleanProfile_Aggressive,
                "Balanced" => Strings.CleanProfile_Balanced,
                "Conservative" => Strings.CleanProfile_Conservative,
                "OffPeakOnly" => Strings.CleanProfile_OffPeakOnly,
                "Manual" => Strings.CleanProfile_Manual,
                _ => token ?? string.Empty
            },
            "Speed" => token switch
            {
                "Slow" => Strings.Speed_Slow,
                "Medium" => Strings.Speed_Medium,
                "Fast" => Strings.Speed_Fast,
                _ => token ?? string.Empty
            },
            "BatteryCondition" => token switch
            {
                "Below" => Strings.Battery_Below,
                "Above" => Strings.Battery_Above,
                _ => token ?? string.Empty
            },
            "AcPower" => token switch
            {
                "Connected" => Strings.AcPower_Connected,
                "Disconnected" => Strings.AcPower_Disconnected,
                _ => token ?? string.Empty
            },
            "Lid" => token switch
            {
                "Closed" => Strings.Lid_Closed,
                "Open" => Strings.Lid_Open,
                _ => token ?? string.Empty
            },
            _ => token switch
            {
                "Auto" => Strings.SettingsView_BackendAuto,
                "WmiBios" => Strings.SettingsView_BackendWmiBios,
                "Wmi" => Strings.SettingsView_BackendWmi,
                "Ec" => Strings.SettingsView_BackendEc,
                "TopLeft" => Strings.Osd_PositionTopLeft,
                "TopCenter" => Strings.Osd_PositionTopCenter,
                "TopRight" => Strings.Osd_PositionTopRight,
                "BottomLeft" => Strings.Osd_PositionBottomLeft,
                "Above" => Strings.Battery_Above,
                "Below" => Strings.Battery_Below,
                "BottomCenter" => Strings.Osd_PositionBottomCenter,
                "BottomRight" => Strings.Osd_PositionBottomRight,
                "Primary" => Strings.Osd_TargetPrimary,
                "ActiveWindow" => Strings.Osd_TargetActiveWindow,
                "MouseCursor" => Strings.Osd_TargetMouseCursor,
                "Compact" => Strings.Osd_DensityCompact,
                "Balanced" => Strings.Osd_DensityBalanced,
                "Comfortable" => Strings.Osd_DensityComfortable,
                "Cyan" => Strings.Osd_AccentCyan,
                "Orange" => Strings.Osd_AccentOrange,
                "Teal" => Strings.Osd_AccentTeal,
                "Magenta" => Strings.Osd_AccentMagenta,
                _ => token ?? string.Empty
            }
        };

        /// <summary>Localized keyboard lighting apply status (Core emits canonical English).</summary>
        public static string KeyboardApplyStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status)) return Strings.KbdStatus_Unknown;
            var s = status.Trim();

            var v2Applied = Regex.Match(s, @"^Applied via V2 (.+)\. (.+)$");
            if (v2Applied.Success)
                return string.Format(Strings.KbdStatus_AppliedViaV2Format, v2Applied.Groups[1].Value, KeyboardVerification(v2Applied.Groups[2].Value));

            var v2Accepted = Regex.Match(s, @"^V2 (.+) accepted the write but did not verify: (.+)$");
            if (v2Accepted.Success)
                return string.Format(Strings.KbdStatus_V2AcceptedNotVerifiedFormat, v2Accepted.Groups[1].Value, KeyboardVerification(v2Accepted.Groups[2].Value));

            var v2Unverified = Regex.Match(s, @"^V2 (.+) did not verify: (.+)$");
            if (v2Unverified.Success)
                return string.Format(Strings.KbdStatus_V2NotVerifiedFormat, v2Unverified.Groups[1].Value, KeyboardVerification(v2Unverified.Groups[2].Value));

            if (s.StartsWith("Keyboard lighting apply failed: ", StringComparison.Ordinal))
                return string.Format(Strings.KbdStatus_ApplyFailedFormat, s.Substring("Keyboard lighting apply failed: ".Length));

            return s switch
            {
                "Applied through individual WMI zone writes." => Strings.KbdStatus_AppliedWmiZones,
                "WMI BIOS ColorTable accepted the write. Verify the intended physical surface changed; on some models this may be a light bar rather than the keyboard." => Strings.KbdStatus_ColorTableAccepted,
                "Applied via OMEN Gaming Hub proxy ColorTable fallback." => Strings.KbdStatus_AppliedOghProxy,
                "Applied via experimental EC fallback after WMI methods failed." => Strings.KbdStatus_AppliedEcFallback,
                "Experimental EC keyboard write was throttled to protect the EC." => Strings.KbdStatus_EcThrottled,
                "Applied via experimental EC keyboard register writes." => Strings.KbdStatus_AppliedEc,
                "All keyboard lighting backends failed. Colors may not be applied." => Strings.KbdStatus_AllFailed,
                _ => s
            };
        }

        private static string KeyboardVerification(string status)
        {
            if (status.Contains("Readback verified", StringComparison.OrdinalIgnoreCase)) return Strings.KbdStatus_ReadbackVerified;
            if (status.Contains("did not verify", StringComparison.OrdinalIgnoreCase) ||
                status.Contains("not verified", StringComparison.OrdinalIgnoreCase)) return Strings.KbdStatus_ReadbackNotVerified;
            return status;
        }

        /// <summary>Localized physical lighting surface reported by the keyboard backend.</summary>
        public static string KeyboardSurface(string? surface)
        {
            return surface?.Trim() switch
            {
                "HP WMI ColorTable zones (keyboard or light bar depending model wiring)" => Strings.KbdSurface_WmiColorTable,
                "HP WMI individual keyboard zones" => Strings.KbdSurface_WmiZones,
                "Keyboard zones (experimental EC)" => Strings.KbdSurface_EcZones,
                "Keyboard zones (experimental EC fallback)" => Strings.KbdSurface_EcZonesFallback,
                "OGH-proxied HP lighting zones" => Strings.KbdSurface_OghZones,
                "Not recorded" => Strings.LightingViewModel_NotRecorded,
                "Unavailable" => Strings.KbdSurface_Unavailable,
                "Unknown" => Strings.KbdSurface_Unknown,
                null or "" => Strings.KbdSurface_Unknown,
                var other => other
            };
        }
        /// <summary>Localized default Corsair lighting preset names; user-created names pass through.</summary>
        public static string CorsairPreset(string? name)
        {
            return name switch
            {
                "Sync Static" => Strings.CorsairPreset_SyncStatic,
                "Sync Wave" => Strings.CorsairPreset_SyncWave,
                "Red" => Strings.CorsairPreset_Red,
                "Green" => Strings.CorsairPreset_Green,
                "Blue" => Strings.CorsairPreset_Blue,
                "Purple" => Strings.CorsairPreset_Purple,
                "Cyan" => Strings.CorsairPreset_Cyan,
                "White" => Strings.CorsairPreset_White,
                _ => name ?? string.Empty
            };
        }
        /// <summary>Brand label for peripheral cards; product/suite names (iCUE, G HUB) stay as-is.</summary>
        public static string Brand(string? brand)
        {
            return brand?.Trim() switch
            {
                "Corsair" => Strings.Brand_Corsair,
                "Logitech" => Strings.Brand_Logitech,
                "Razer" => Strings.Brand_Razer,
                "HP Omen" => Strings.Brand_HPOmen,
                null or "" => string.Empty,
                var other => other
            };
        }
        /// <summary>Peripheral device type (enum name to label across the Corsair/Logitech/Razer enums).</summary>
        public static string DeviceType(string? type)
        {
            return type?.Trim() switch
            {
                "Keyboard" => Strings.DeviceType_Keyboard,
                "Mouse" => Strings.DeviceType_Mouse,
                "Headset" => Strings.DeviceType_Headset,
                "MouseMat" or "Mousemat" => Strings.DeviceType_MouseMat,
                "Accessory" => Strings.DeviceType_Accessory,
                "WirelessDongle" => Strings.DeviceType_WirelessDongle,
                "Keypad" => Strings.DeviceType_Keypad,
                "ChromaLink" => Strings.DeviceType_ChromaLink,
                "Speaker" => Strings.DeviceType_Speaker,
                "Unknown" => Strings.DeviceType_Unknown,
                null or "" => Strings.DeviceType_Unknown,
                var other => other
            };
        }
        /// <summary>
        /// Localized label for FanService.FanControlStateDescription. The canonical English text stays in
        /// Core (it is also what the pinned-fan check inspects); only the display copy changes.
        /// </summary>
        public static string FanControlState(string? state)
        {
            if (string.IsNullOrWhiteSpace(state)) return Strings.FanState_BiosAuto;
            if (state == "Thermal protection (overriding)") return Strings.FanState_ThermalProtection;
            if (state == "Diagnostic mode (curve suspended)") return Strings.FanState_DiagnosticMode;
            if (state == "BIOS auto control") return Strings.FanState_BiosAuto;

            const string curvePrefix = "Fan curve active \u2014 ";
            if (state.StartsWith(curvePrefix, StringComparison.Ordinal))
                return string.Format(Strings.FanState_CurveActiveFormat, FanPresetName(state.Substring(curvePrefix.Length)));

            const string presetPrefix = "Preset: ";
            if (state.StartsWith(presetPrefix, StringComparison.Ordinal))
                return string.Format(Strings.FanState_PresetFormat, FanPresetName(state.Substring(presetPrefix.Length)));

            return state;
        }

        /// <summary>Localized monitoring health word used inside resume self-check sentences.</summary>
        public static string MonitoringHealth(MonitoringHealthStatus? status) => status switch
        {
            MonitoringHealthStatus.Healthy => Strings.Resume_HealthHealthy,
            MonitoringHealthStatus.Degraded => Strings.Resume_HealthDegraded,
            MonitoringHealthStatus.Stale => Strings.Resume_HealthStale,
            _ => Strings.Resume_HealthUnknown
        };

        // Canonical Core diagnosis sentences (CpuUndervoltProvider / AmdUndervoltProvider). They are
        // matched by text so the Core classes stay untouched; unknown text is returned unchanged.
        private const string UndervoltXtuBlock = "Intel XTU service detected. XTU blocks MSR access for other applications. To use OmenCore undervolting:\n1. Open Services (services.msc)\n2. Find 'Intel(R) Extreme Tuning Utility' service\n3. Stop the service and set to 'Disabled'\n4. Restart OmenCore";
        private const string UndervoltMsrUnavailable = "MSR access backend is unavailable. Install PawnIO (Secure Boot compatible) and reboot to enable CPU undervolting.";
        private const string UndervoltCannotVerify = "Cannot verify applied voltage offsets because the MSR backend is unavailable. Showing last requested values.";
        private const string UndervoltPerCoreIntel = "Per-core voltage offsets were requested but were not written - this backend only applies the global Core/Cache offsets.";
        private const string UndervoltPerCoreAmd = "Per-core voltage offsets were requested but were not written - the AMD Curve Optimizer path only applies a single all-core value.";
        private const string UndervoltAmdSmuUnavailable = "AMD SMU backend is unavailable. Install PawnIO, run OmenCore as administrator, and reboot if the driver was just installed.";
        private const string UndervoltRyzenAi9 = "Ryzen AI 9 Curve Optimizer path is experimental. Use conservative offsets and verify stability.";
        private const string UndervoltUnknownAmdFamily = "Unknown AMD CPU family. SMU command addresses cannot be validated safely for Curve Optimizer writes.";

        /// <summary>Localizes the undervolt provider's warning / runtime-block sentences for display.</summary>
        public static string UndervoltDiagnostic(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text ?? string.Empty;

            var result = text
                .Replace(UndervoltXtuBlock, Strings.Undervolt_WarnXtuBlock)
                .Replace(UndervoltMsrUnavailable, Strings.Undervolt_WarnMsrUnavailable)
                .Replace(UndervoltCannotVerify, Strings.Undervolt_WarnCannotVerify)
                .Replace(UndervoltPerCoreIntel, Strings.Undervolt_WarnPerCoreIntel)
                .Replace(UndervoltPerCoreAmd, Strings.Undervolt_WarnPerCoreAmd)
                .Replace(UndervoltAmdSmuUnavailable, Strings.Undervolt_WarnAmdSmuUnavailable)
                .Replace(UndervoltRyzenAi9, Strings.Undervolt_WarnRyzenAi9)
                .Replace(UndervoltUnknownAmdFamily, Strings.Undervolt_WarnUnknownAmdFamily);

            result = Regex.Replace(result,
                @"External undervolt detected via (.+?)\. OmenCore may conflict with this application\.",
                m => string.Format(Strings.Undervolt_WarnExternalFormat, m.Groups[1].Value));
            result = Regex.Replace(result,
                @"CPU (.+?) does not expose a supported Curve Optimizer control path on this firmware\.",
                m => string.Format(Strings.Undervolt_WarnCpuNoCurveOptimizerFormat, m.Groups[1].Value));
            result = Regex.Replace(result,
                @"The iGPU Curve Optimizer offset was requested but not written: there is no confirmed iGPU CO message for the (.+?) family, so only the all-core offset was applied\.",
                m => string.Format(Strings.Undervolt_WarnIgpuNoMessageFormat, m.Groups[1].Value));
            result = Regex.Replace(result,
                @"The iGPU Curve Optimizer offset was requested but the SMU refused it \(status: (.+?)\)\. The all-core offset was applied\.",
                m => string.Format(Strings.Undervolt_WarnIgpuSmuRefusedFormat, m.Groups[1].Value));
            result = Regex.Replace(result,
                @"The iGPU Curve Optimizer offset was requested but not written: the (.+?) family has an upstream iGPU CO message, but OmenCore has not validated it on (.+?) yet, so only the all-core offset was applied\.",
                m => string.Format(Strings.Undervolt_WarnIgpuUnvalidatedFormat, m.Groups[1].Value, m.Groups[2].Value));
            result = Regex.Replace(result,
                @"The iGPU Curve Optimizer offset was requested but not written: there is no confirmed iGPU CO message for the (.+?) family \((.+?)\), so only the all-core offset was applied\.",
                m => string.Format(Strings.Undervolt_WarnIgpuNoConfirmedFormat, m.Groups[1].Value, m.Groups[2].Value));

            return result;
        }

        /// <summary>
        /// Capability-database model names carry an English generation suffix. Translate only the
        /// suffix, so the product name ("OMEN 15/17") stays exactly as the database stores it.
        /// </summary>
        public static string ModelName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name ?? string.Empty;
            var text = name.Trim();

            // Some callers append the ProductId: "OMEN (2025 generation) (8D3F)". Translate the
            // generation part and keep that trailing id attached.
            var year = Regex.Match(text,
                @"^(?<name>.*) \((?<from>\d{4})(?:-(?<to>\d{4}))? generation\)(?<tail> \([^()]*\))?$");
            if (year.Success)
            {
                var generation = year.Groups["to"].Success
                    ? string.Format(Strings.ModelName_YearRangeFormat, year.Groups["from"].Value, year.Groups["to"].Value)
                    : string.Format(Strings.ModelName_YearFormat, year.Groups["from"].Value);
                return year.Groups["name"].Value + generation + year.Groups["tail"].Value;
            }

            var legacy = Regex.Match(text, @"^(?<name>.*) \(legacy/unknown generation\)(?<tail> \([^()]*\))?$");
            if (legacy.Success)
            {
                return legacy.Groups["name"].Value + Strings.ModelName_LegacyUnknown + legacy.Groups["tail"].Value;
            }

            return text;
        }

        /// <summary>
        /// The RGB manager reports sync work by internal effect id ("color:#RRGGBB", "effect:wave",
        /// "preset:Name", "off"). Those ids are data; the sync detail line needs a readable label.
        /// </summary>
        public static string RgbEffectId(string? effectId)
        {
            var text = effectId?.Trim() ?? string.Empty;
            if (text.StartsWith("color:", StringComparison.Ordinal))
                return $"{Strings.Lighting_StaticEffectLabel} {text.Substring("color:".Length)}";
            if (text.StartsWith("pulse:", StringComparison.Ordinal))
            {
                // "pulse:#RRGGBB:1000" - the interval is an implementation detail; show colour only.
                var body = text.Substring("pulse:".Length);
                var cut = body.LastIndexOf(':');
                var hex = cut > 0 ? body.Substring(0, cut) : body;
                return $"{Strings.Lighting_PulseEffectLabel} {hex}";
            }
            if (text.StartsWith("preset:", StringComparison.Ordinal))
                return CorsairPreset(text.Substring("preset:".Length));

            return text switch
            {
                "effect:breathing" => Strings.KeyboardFx_Breathing,
                "effect:spectrum" => Strings.LightingView_SpectrumCycle,
                "effect:wave" => Strings.KeyboardFx_Wave,
                "off" => Strings.RgbScene_NameLightsOff,
                _ => text
            };
        }

        /// <summary>Localized game-library platform filter (enum name to label; brands pass through).</summary>
        public static string PlatformFilter(object? value)
        {
            return value?.ToString() switch
            {
                "All" => Strings.PlatformFilter_All,
                "Manual" => Strings.PlatformFilter_Manual,
                null => string.Empty,
                var s => s
            };
        }
        public static string Scene(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name ?? string.Empty;
            return name switch
            {
                "OMEN Red" => Strings.RgbScene_NameOmenRed,
                "Gaming" => Strings.RgbScene_NameGaming,
                "Night Mode" => Strings.RgbScene_NameNightMode,
                "Work" => Strings.RgbScene_NameWork,
                "Rainbow" => Strings.RgbScene_NameRainbow,
                "Heat Wave" => Strings.RgbScene_NameHeatWave,
                "Calm Pulse" => Strings.RgbScene_NameCalmPulse,
                "Cool Blue" => Strings.RgbScene_NameCoolBlue,
                "Ambient" => Strings.RgbScene_NameAmbient,
                "Audio Reactive" => Strings.RgbScene_NameAudioReactive,
                "Lights Off" => Strings.RgbScene_NameLightsOff,
                "Purple Haze" => Strings.RgbScene_NamePurpleHaze,
                "White" => Strings.RgbScene_NameWhite,
                "Wave Blue" => Strings.RgbScene_NameWaveBlue,
                "Wave Red" => Strings.RgbScene_NameWaveRed,
                "Breathing Green" => Strings.RgbScene_NameBreathingGreen,
                "Reactive Purple" => Strings.RgbScene_NameReactivePurple,
                "Spectrum Flow" => Strings.RgbScene_NameSpectrumFlow,
                "Cyberpunk" => Strings.RgbScene_NameCyberpunk,
                "Sunset" => Strings.RgbScene_NameSunset,
                "Forest" => Strings.RgbScene_NameForest,
                "Ocean" => Strings.RgbScene_NameOcean,
                "Lava" => Strings.RgbScene_NameLava,
                "Ice" => Strings.RgbScene_NameIce,
                "Stealth" => Strings.RgbScene_NameStealth,
                "Off" => Strings.RgbScene_NameOff,
                "None" => Strings.RgbScene_NameNone,
                _ when Regex.IsMatch(name, "^Custom Scene \\d+$")
                    => string.Format(Strings.RgbScene_NameCustomFormat, name.Substring("Custom Scene ".Length)),
                _ => name
            };
        }

        public static string AudioViz(AudioVisualizationMode mode) => mode switch
        {
            AudioVisualizationMode.Pulse => Strings.AudioViz_Pulse,
            AudioVisualizationMode.Spectrum => Strings.AudioViz_Spectrum,
            AudioVisualizationMode.VuMeter => Strings.AudioViz_VuMeter,
            AudioVisualizationMode.Wave => Strings.AudioViz_Wave,
            AudioVisualizationMode.BeatSync => Strings.AudioViz_BeatSync,
            _ => mode.ToString()
        };
        /// <summary>Maps keyboard-effect/theme/speed/direction names (and light-bar effect names)
        /// to localized display strings. Wire/data values stay canonical English.</summary>
        public static string Fx(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name ?? string.Empty;
            return name switch
            {
                "Colour cycle" => Strings.KeyboardFx_ColourCycle,
                "Starlight" => Strings.KeyboardFx_Starlight,
                "Breathing" => Strings.KeyboardFx_Breathing,
                "Ghosting" => Strings.KeyboardFx_Ghosting,
                "Ripple" => Strings.KeyboardFx_Ripple,
                "Wave" => Strings.KeyboardFx_Wave,
                "OMEN X" => Strings.KeyboardFx_OmenX,
                "Raindrop" => Strings.KeyboardFx_Raindrop,
                "Audio pulse" => Strings.KeyboardFx_AudioPulse,
                "Confetti" => Strings.KeyboardFx_Confetti,
                "Sun" => Strings.KeyboardFx_Sun,
                "Swipe" => Strings.KeyboardFx_Swipe,
                "Volcano" => Strings.KeyboardTheme_Volcano,
                "Jungle" => Strings.KeyboardTheme_Jungle,
                "Ocean" => Strings.RgbScene_NameOcean,
                "Rainbow" => Strings.RgbScene_NameRainbow,
                "Slow" => Strings.KeyboardSpeed_Slow,
                "Medium" => Strings.KeyboardSpeed_Medium,
                "Fast" => Strings.KeyboardSpeed_Fast,
                "Left to right" => Strings.KeyboardDir_LeftToRight,
                "Right to left" => Strings.KeyboardDir_RightToLeft,
                "Up" => Strings.KeyboardDir_Up,
                "Down" => Strings.KeyboardDir_Down,
                "Inward" => Strings.KeyboardDir_Inward,
                "Outward" => Strings.KeyboardDir_Outward,
                "Clockwise" => Strings.KeyboardDir_Clockwise,
                "Anticlockwise" => Strings.KeyboardDir_Anticlockwise,
                _ when Regex.IsMatch(name, @"^(\d+) custom colour\(s\)$")
                    => string.Format(Strings.DeviceLighting_CustomColorsFormat, Regex.Replace(name, @"\D", "")),
                _ => name
            };
        }

        public static string Fx(object? value) => value switch
        {
            null => string.Empty,
            string s => Fx(s),
            _ => Fx(value.ToString())
        };
    }
    /// <summary>Displays canonical English option names (speeds, directions, effects, themes)
    /// in the current UI language while keeping the underlying values unchanged.</summary>
    public class FxNameDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.Fx(value);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
    /// <summary>Default Corsair lighting preset names shown in the preset picker.</summary>
    public class CorsairPresetNameDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.CorsairPreset(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
    /// <summary>Game-library platform filter labels (All / Manually added localized).</summary>
    public class PlatformFilterDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.PlatformFilter(value);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
    public class SceneDisplayNameConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.Scene(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class AudioVizModeDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is AudioVisualizationMode mode ? DisplayNames.AudioViz(mode) : value?.ToString() ?? string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Maps canonical bloatware risk levels to localized badges; keeps the enum untouched in data.
    public class RiskLevelDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => (value?.ToString()) switch
            {
                "Low" => Strings.BloatwareManagerView_Low,
                "Medium" => Strings.BloatwareManagerView_Med,
                "High" => Strings.BloatwareManagerView_High,
                _ => value?.ToString() ?? string.Empty
            };

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Shows the canonical fallback model name ("Unknown OMEN") localized; real model names pass through.
    public class ModelNameDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value as string is string s && s == "Unknown OMEN"
                ? Strings.DiagnosticsView_UnknownModel
                : DisplayNames.ModelName(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Displays the GPU switch enum localized in the selector; the enum itself is unchanged.
    public class GpuSwitchModeDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is GpuSwitchMode mode ? DisplayNames.GpuSwitchName(mode) : value?.ToString() ?? string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Displays canonical boost levels ("Minimum"/"Medium"/...) localized; the stored value is unchanged.
    public class GpuBoostLevelDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.BoostLevel(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Formats an integer minute value with the localized "{0} 分钟" pattern.
    public class MinutesDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is int minutes ? string.Format(Strings.SettingsView_MinutesFormat, minutes) : value?.ToString() ?? string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Localizes diagnostic text by domain: ConverterParameter = fan | rpm | evidence | error.
    public class DiagnosticTextDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (parameter as string) switch
        {
            "fan" => DisplayNames.FanDiagFanName(value as string),
            "rpm" => DisplayNames.FanDiagRpm(value as string),
            "evidence" => DisplayNames.FanDiagEvidence(value as string),
            "error" => DisplayNames.FanDiagError(value as string),
            _ => value?.ToString() ?? string.Empty
        };

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Displays automation trigger enums localized in the rule editor.
    public class AutomationTriggerDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.AutomationTrigger(value);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Shows the localized stock name of a new rule in its editable text box while the bound
    /// value (persisted to config.json) stays canonical English; on edit, the localized stock
    /// name converts back to the canonical default and anything else is kept as typed.
    /// ConverterParameter: "AutomationRule" or "ScheduleRule".
    public class DefaultRuleNameDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.DefaultRuleName(value as string, parameter as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.DefaultRuleNameToCanonical(value as string, parameter as string);
    }

    /// Localized bloatware category for the list column; the enum itself is unchanged.
    public class BloatwareCategoryDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.BloatwareCategory(value);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Localized bloatware item type for the list column; the enum itself is unchanged.
    public class BloatwareTypeDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.BloatwareType(value);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// Displays settings dropdown tokens (keyboard backend / OSD position, target, density, accent) localized.
    public class SettingsTokenDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => DisplayNames.SettingsToken(value as string, parameter as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}