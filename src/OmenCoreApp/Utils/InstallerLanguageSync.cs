using System;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using OmenCore.Localization;

namespace OmenCore.Utils
{
    /// <summary>
    /// Keeps the Windows uninstall entry's "Inno Setup: Language" value in step with the app's
    /// current UI language. unins000.exe reads that value when it starts and renders every
    /// uninstaller message (confirmation caption, body, progress pages) in that language, and
    /// Setup itself reads the same value (UsePreviousLanguage) to preselect the language on the
    /// next run — so keeping it current makes uninstall/repair/modify follow the app's language:
    /// the app's persisted choice once the app has run, the install-time choice before that, and
    /// the first [Languages] entry (English) when no value exists. Portable runs
    /// (OMENCORE_CONFIG_DIR) never touch the registry.
    /// </summary>
    public static class InstallerLanguageSync
    {
        private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string LanguageValueName = "Inno Setup: Language";
        private const string AppPathValueName = "Inno Setup: App Path";

        /// <summary>
        /// UI culture → the [Languages] entry name Inno compiled into the uninstaller. Null for
        /// system languages we do not ship: the entry keeps whatever Setup last wrote there.
        /// </summary>
        public static string? ToInstallerLanguageName(CultureInfo uiCulture) =>
            uiCulture.TwoLetterISOLanguageName switch
            {
                "en" => "english",
                "ru" => "russian",
                "tr" => "turkish",
                "zh" => "chinesesimplified",
                _ => null
            };

        /// <summary>
        /// Writes the app's current language into the matching uninstall entry, if this is an
        /// installed (non-portable) copy. The entry is located by its "Inno Setup: App Path"
        /// pointing at this exe's directory, so nothing about the AppId is hardcoded. Failures
        /// are logged and swallowed: display-language sync must never break the app.
        /// </summary>
        public static void Sync(string appLanguageCode)
        {
            try
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMENCORE_CONFIG_DIR")))
                {
                    return; // portable run: registry stays untouched
                }

                var installerName = ToInstallerLanguageName(Language.Resolve(appLanguageCode));
                if (installerName == null)
                {
                    return;
                }

                var exeDirectory = Path.GetDirectoryName(Environment.ProcessPath);
                if (string.IsNullOrEmpty(exeDirectory))
                {
                    return;
                }

                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var uninstall = baseKey.OpenSubKey(UninstallKeyPath, writable: true);
                if (uninstall == null)
                {
                    return;
                }

                foreach (var keyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(keyName, writable: true);
                        var appPath = entry?.GetValue(AppPathValueName) as string;
                        if (entry == null || string.IsNullOrEmpty(appPath) ||
                            !string.Equals(Path.GetFullPath(appPath), exeDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var current = entry.GetValue(LanguageValueName) as string;
                        if (!string.Equals(current, installerName, StringComparison.Ordinal))
                        {
                            entry.SetValue(LanguageValueName, installerName);
                            App.Logging.Info($"Uninstaller language synced to '{installerName}' (app language '{appLanguageCode}')");
                        }

                        return;
                    }
                    catch (Exception entryEx)
                    {
                        // One entry with restrictive ACLs or a malformed path must not abort the
                        // scan for our own entry.
                        App.Logging.Info($"Skipping uninstall entry '{keyName}' during language sync: {entryEx.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logging.Warn($"Failed to sync uninstaller language: {ex.Message}");
            }
        }
    }
}
