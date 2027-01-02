using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using OmenCore.Hardware;
using OmenCore.Services;
using OmenCore.Utils;
using OmenCore.ViewModels;
using OmenCore.Views;

namespace OmenCore
{
    public partial class App : Application
    {
        private static Mutex? _singleInstanceMutex;

        /// <summary>False for a short helper run (--watchdog, --restore-fans, a second launch).</summary>
        private bool _isMainInstance;

        // Global\ so two sessions (RDP, fast user switch) cannot both drive the fans. A
        // session-local mutex gave each session its own copy, so a second controller could write
        // the same EC/WMI registers underneath the first. Only one process may own the hardware.
        private const string MutexName = @"Global\OmenCore_SingleInstance_Mutex";

        // Creation of the global name can fail for a different user's session (the default mutex
        // DACL only grants the creator), so fall back to a per-session name there: another user
        // must not block this one, but this user must not run two copies either.
        private const string SessionMutexName = "OmenCore_SingleInstance_Mutex";
        
        private IServiceProvider? _serviceProvider;
        private TaskbarIcon? _trayIcon;
        private TrayIconService? _trayIconService;
        private RuntimeStateEngine? _runtimeStateEngine;
        
        // Track remote session state to prevent window activation during RDP
        private static bool _isInRemoteSession;
        private static DateTime _lastSessionUnlock = DateTime.MinValue;
        private const int SessionUnlockGracePeriodMs = 2000;  // Ignore activations for 2s after unlock

        public static LoggingService Logging => AppHost.Logging;
        public static ConfigurationService Configuration => AppHost.Configuration;
        public static IServiceProvider? ServiceProvider => ((App)Current)._serviceProvider;
        
        /// <summary>
        /// Returns true if a remote session change recently occurred that should suppress window activation.
        /// </summary>
        public static bool ShouldSuppressWindowActivation =>
            _isInRemoteSession || (DateTime.Now - _lastSessionUnlock).TotalMilliseconds < SessionUnlockGracePeriodMs;
        
        /// <summary>
        /// Tray icon service instance for external access (e.g., from SettingsViewModel).
        /// </summary>
        public static TrayIconService? TrayIcon { get; private set; }

        // HRESULT emitted when RTSS/D3D hooks corrupt WPF's render channel
        private const int UCEERR_RENDERTHREADFAILURE = unchecked((int)0x88980406);

        public App()
        {
            ForceInvariantNumberFormatting();
            WireUiThreadMarshaller();

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        /// <summary>
        /// Wires OmenCore.Core's UI-thread-agnostic UiThreadMarshaller to this app's real WPF
        /// Dispatcher. Core services (Corsair/Logitech discovery, hardware monitoring's sample
        /// buffer, thermal sensor reads, notifications) call through UiThreadMarshaller instead
        /// of touching System.Windows directly, so Core doesn't need a WPF reference at all -
        /// this is the one place that fact gets undone for the WPF host. Must run before any of
        /// those services can be constructed, so it's the second thing the constructor does.
        /// </summary>
        private static void WireUiThreadMarshaller()
        {
            OmenCore.Utils.UiThreadMarshaller.BeginInvoke = OmenCore.Utils.DispatcherHelper.RunOnUiThread;
            OmenCore.Utils.UiThreadMarshaller.IsOnUiThread = OmenCore.Utils.DispatcherHelper.IsOnUiThread;
            OmenCore.Utils.UiThreadMarshaller.ShouldSuppressActivation = () => ShouldSuppressWindowActivation;
            OmenCore.Utils.UiThreadMarshaller.InvokeAsync = async action =>
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    await dispatcher.InvokeAsync(action);
                }
                else
                {
                    action();
                }
            };
        }

        /// <summary>
        /// Forces period-decimal number formatting everywhere, regardless of the user's Windows
        /// locale. This app has no localization (no .resx files, no translated strings anywhere)
        /// - display text is hardcoded English throughout the codebase, in hundreds of call sites
        /// (interpolated strings like $"{temp:F1}", XAML `StringFormat=` bindings, code-behind
        /// `.ToString("F1")` calls). None of them pass an explicit culture, so on a comma-decimal
        /// Windows locale (pt-BR, de-DE, etc.) every one of those renders with a comma instead of
        /// a period - e.g. a dashboard reading "95,0%" instead of "95.0%", confusing at best and
        /// actively misparseable if a user pastes a value into anything expecting a period.
        ///
        /// Fixing the display sites individually isn't practical (400+ occurrences across 50+
        /// files) or the right fix anyway - the app never intended locale-sensitive number
        /// formatting, it just inherited the OS default by never overriding it. This sets the
        /// default culture for every thread the app creates (UI thread and any background
        /// Task.Run/ThreadPool work alike) and overrides the WPF FrameworkElement.Language
        /// metadata default, which is what XAML `StringFormat=` bindings actually format against
        /// - CultureInfo.CurrentCulture alone does not reach those. Must run before any window,
        /// timer, or background thread is created, so it's the first thing this constructor does.
        /// </summary>
        private static void ForceInvariantNumberFormatting()
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.InvariantCulture.IetfLanguageTag)));
        }

        /// <summary>
        /// Force WPF into software rendering so RTSS/D3D hooks cannot corrupt the render channel.
        /// Called at startup when RTSS is detected or when the user enables the setting.
        /// </summary>
        public static void EnableSoftwareRendering()
        {
            _softwareRenderingRequired = true;
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            Logging.Info("Software rendering enabled (RTSS compatibility mode)");
        }

        private static bool _softwareRenderingRequired;

        /// <summary>
        /// Lets go of the graphics device while the main window is in the tray, where nothing is drawn with it.
        /// Measured with a test window: 101 MB private memory down to 72 MB.
        /// </summary>
        private static void SetRenderModeForWindow(bool visible)
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode =
                RenderModeForWindow(visible, _softwareRenderingRequired);
        }

        internal static System.Windows.Interop.RenderMode RenderModeForWindow(bool visible, bool softwareRequired) =>
            visible && !softwareRequired
                ? System.Windows.Interop.RenderMode.Default
                : System.Windows.Interop.RenderMode.SoftwareOnly;

        private static bool IsRtssRunning()
        {
            try
            {
                return System.Diagnostics.Process.GetProcessesByName("RTSS").Length > 0
                    || System.Diagnostics.Process.GetProcessesByName("RTSSHooksLoader64").Length > 0
                    || System.Diagnostics.Process.GetProcessesByName("RTSSHooksLoader").Length > 0;
            }
            catch { return false; }
        }

        private SessionSentinel? _sessionSentinel;

        /// <summary>Keeps the chrome inside Windows' high-contrast palette (WP-45).</summary>
        private Utils.HighContrastTheme? _highContrastTheme;

        /// <summary>
        /// Raised when the display scale changes (Settings combo box or Ctrl +/-/0). The main window
        /// owns the transform, so it listens; going through App keeps the view model from needing a
        /// reference to a specific window.
        /// </summary>
        internal static event Action<int>? UiScaleChanged;

        internal static void RequestUiScale(int percent) => UiScaleChanged?.Invoke(percent);

        /// <summary>
        /// Windows raises one event for every system parameter. Only HighContrast matters here, and
        /// the theme is idempotent, so a switch mid-session repaints without a restart.
        /// </summary>
        private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SystemParameters.HighContrast))
            {
                return;
            }

            try
            {
                _highContrastTheme?.ApplyIfNeeded();
                Logging.Info($"High contrast changed at runtime; palette now applied: {_highContrastTheme?.IsApplied}");
            }
            catch (Exception ex)
            {
                Logging.Warn($"High contrast switch failed: {ex.Message}");
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Installer/uninstaller hand-back. Before the single-instance check so it works whether
            // or not OmenCore is still running, and before DI so it never builds services, starts a
            // HardwareWorker or creates a tray icon. The installer force-stops the GUI (it holds the
            // exe open), which skips OnExit and the EC reset in FanService.Dispose - the firmware Max
            // flag then outlives the app and leaves the fans pinned after an uninstall.
            if (e.Args.Any(a => string.Equals(a, "--restore-fans", StringComparison.OrdinalIgnoreCase)))
            {
                Logging.Initialize();
                Logging.Info("--restore-fans: handing fan control back to the BIOS (installer/uninstaller path)");

                var restored = FanHandback.RestoreToBiosAuto(Logging);
                Logging.Info(restored
                    ? "--restore-fans: complete"
                    : "--restore-fans: nothing to hand back (WMI BIOS unavailable or the write was refused)");

                Shutdown(restored ? 0 : 1);
                return;
            }

            // Roadmap I.3: the scheduled watchdog task. Silent unless the last session died without a clean
            // exit, in which case its fan levels may still be applied: hand them back once. Never while any
            // other OmenCore process is running (a fresh session may not have written its record yet).
            if (e.Args.Any(a => string.Equals(a, "--watchdog", StringComparison.OrdinalIgnoreCase)))
            {
                var self = System.Diagnostics.Process.GetCurrentProcess();
                var othersRunning = System.Diagnostics.Process.GetProcessesByName(self.ProcessName).Any(p => p.Id != self.Id);
                if (!othersRunning)
                {
                    SessionSentinel.HandBackFansIfOrphaned(SessionSentinel.DefaultDirectory(), () =>
                    {
                        Logging.Initialize();
                        Logging.Info("--watchdog: the last OmenCore session ended without a clean exit; handing fan control back to the BIOS");
                        return FanHandback.RestoreToBiosAuto(Logging);
                    });
                }
                Shutdown(0);
                return;
            }

            // Check for single instance - prevent multiple copies running
            if (!AcquireSingleInstance())
            {
                // Another instance is running - try to bring it to front
                BringExistingInstanceToFront();
                Shutdown();
                return;
            }

            _isMainInstance = true;
            base.OnStartup(e);
            Logging.Initialize();
            StartupTimeline.Sink = message => Logging.Info(message);
            StartupTimeline.Mark("onstartup_entered");

            // First line written, before anything that can block or throw.
            //
            // Everything below here can hang: IsRtssRunning enumerates processes, and touching
            // Configuration.Config loads and rewrites the config file. Until this line existed the
            // startup banner came after all of it, so an instance that wedged on the way through
            // left a log file of zero bytes - indistinguishable from one that never ran at all.
            // That is not hypothetical: on 2026-08-08 a process did exactly that, spawned a
            // HardwareWorker, and left it polling the GPU for 22 minutes with nothing on record to
            // say what the process was or how far it had got.
            //
            // The PID is the part that matters. It is what the worker records as its parent, and it
            // is what makes the two logs joinable after the fact.
            Logging.Info($"OmenCore process starting: PID {Environment.ProcessId}, " +
                         $"session {Process.GetCurrentProcess().SessionId}, " +
                         $"args [{string.Join(" ", e.Args)}]");
            StartupTimeline.Mark("first_log_line");

            // Session sentinel, right after the first line for the same reason: if this process dies
            // silently (GitHub #211 - the log just stopped, no shutdown line), the next start can say
            // so and show what Windows recorded about it. Marked clean in OnExit.
            try
            {
                _sessionSentinel = new SessionSentinel(SessionSentinel.DefaultDirectory(), Logging);
                var previousSession = _sessionSentinel.StartSession(AppVersionProvider.GetVersionString());
                if (previousSession != null)
                {
                    Logging.Warn(previousSession.Summarise());
                }
            }
            catch (Exception sentinelEx)
            {
                Logging.Debug($"Session sentinel unavailable: {sentinelEx.Message}");
            }

            StartupTimeline.Mark("session_sentinel_ready");

            // Enable software rendering if RTSS is running or user has opted in via config.
            // Must be set before any WPF window is created to prevent UCEERR_RENDERTHREADFAILURE.
            bool rtssActive = IsRtssRunning();
            if (rtssActive)
            {
                Logging.Warn("RTSS detected at startup — enabling software rendering to prevent render-thread crash (UCEERR_RENDERTHREADFAILURE). The interface is drawn on the CPU while this is on, so heavy pages (Fan Control) can feel slow; setting OmenCore's application detection level to None in RTSS avoids the hooks this guards against (not yet verified).");
                EnableSoftwareRendering();
            }
            else if (Configuration.Config.UseSoftwareRendering)
            {
                EnableSoftwareRendering();
            }

            StartupTimeline.Mark("render_mode_decided");

            // WP-45: follow the high-contrast palette before a window exists, so nothing is laid
            // out in the normal colours first. The theme mutates the shared brushes in place;
            // see HighContrastTheme for why a second resource dictionary cannot do this.
            try
            {
                Utils.HighContrastTheme.LogSink = message => Logging.Warn(message);
                _highContrastTheme = new Utils.HighContrastTheme(Resources);
                _highContrastTheme.ApplyIfNeeded();
                SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;

                if (_highContrastTheme.IsApplied)
                {
                    Logging.Info("High contrast is on; using the system palette for window chrome");
                }
            }
            catch (Exception themeEx)
            {
                Logging.Warn($"High-contrast theme unavailable: {themeEx.Message}");
            }

            // Subscribe to session switch events to prevent window activation during RDP
            SystemEvents.SessionSwitch += OnSessionSwitch;
            
            // Apply log level from configuration
            Logging.Level = Configuration.Config.LogLevel;

            // WP-32: UI language before any window exists, because XAML resolves the localized
            // strings as it loads. This sets the UI culture only - number formatting stays
            // invariant (see ForceInvariantNumberFormatting), so a Russian window still shows
            // "95.0%".
            OmenCore.Localization.Language.Apply(Configuration.Config.Language);
            Logging.Info($"UI language: {Configuration.Config.Language} " +
                         $"(culture {CultureInfo.CurrentUICulture.Name})");
            
            var asm = Assembly.GetExecutingAssembly();
            var fileVer = AppVersionProvider.GetVersionString();
            var asmVer = asm.GetName().Version?.ToString() ?? "unknown";
            Logging.Info($"OmenCore v{fileVer} starting up (Assembly: {asmVer})");
            
            // Log command line arguments for debugging
            if (e.Args.Length > 0)
            {
                Logging.Info($"Command line arguments: {string.Join(" ", e.Args)}");
            }

            // Check for desktop systems and warn (experimental desktop support since v2.8.0)
            if (IsOmenDesktop())
            {
                Logging.Warn("OMEN Desktop PC detected - desktop support is experimental");
                var result = MessageBox.Show(
                    "⚠️ OMEN Desktop PC Detected ⚠️\n\n" +
                    "OmenCore has experimental support for OMEN Desktop systems (25L, 30L, 35L, 40L, 45L).\n\n" +
                    "Desktop fan control uses different hardware interfaces than laptops. " +
                    "Some features may not work correctly:\n\n" +
                    "• Fan speed control may be limited or unavailable\n" +
                    "• Temperature monitoring should work normally\n" +
                    "• RGB control is supported\n\n" +
                    "If you experience any issues, please report them on GitHub or Discord.\n\n" +
                    "Do you want to continue?",
                    "OMEN Desktop - Experimental Support",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                
                if (result != MessageBoxResult.Yes)
                {
                    Logging.Info("User chose not to continue on desktop system");
                    Shutdown();
                    return;
                }
                
                Logging.Info("User chose to continue on desktop system - experimental mode");
            }

            StartupTimeline.Mark("desktop_check");

            OmenCore.Hardware.HardwareBringup.PrefetchNvapi(Logging);

            // Check for driver backend availability
            CheckDriverStatus();
            StartupTimeline.Mark("driver_check");

            // Configure dependency injection
            var services = new ServiceCollection();
            ConfigureServices(services);
            _serviceProvider = services.BuildServiceProvider();
            StartupTimeline.Mark("service_provider_built");

            // WP-31: GetSystemInfo() populates seven WMI classes sequentially and takes ~1.1 s, all
            // of it before the main window can paint - MainViewModel asks for it synchronously. It
            // is memoized behind a lock, so warming it on a pool thread here overlaps that work with
            // hardware bring-up and tray construction instead of adding to time-to-interactive.
            _ = Task.Run(() =>
            {
                try
                {
                    _serviceProvider!.GetRequiredService<SystemInfoService>().GetSystemInfo();
                }
                catch (Exception ex)
                {
                    Logging.Debug($"System info prefetch failed: {ex.Message}");
                }
            });

            // Initialize system tray
            InitializeTrayIcon();
            StartupTimeline.Mark("tray_initialized");

            // Ensure worker starts with app startup (not only when fallback paths are exercised).
            TryStartHardwareWorkerBootstrap();
            StartupTimeline.Mark("worker_bootstrap");

            // Check if we should start minimized to tray
            // Priority: command line flag > config setting
            // WP-33: --nav-cycle[=N] measures navigation instead of being sat in front of. See
            // ParseNavCyclePasses and MainWindow.RunNavCycleAsync; the CLI's `nav` verb is the
            // caller, and the report it reads is written by the window after the cycle.
            int? navCyclePasses = ParseNavCyclePasses(e.Args);

            bool hasMinimizedFlag = e.Args.Contains("--minimized") || e.Args.Contains("-m") || e.Args.Contains("/minimized");
            bool hasHeadlessFlag = e.Args.Contains("--headless") || e.Args.Contains("-h") || e.Args.Contains("/headless");

            // Safety: only explicit CLI args should suppress the main window.
            // A persisted config flag can otherwise trap normal launches in tray-only mode.
            bool headlessMode = hasHeadlessFlag;
            bool startMinimized = hasMinimizedFlag || headlessMode || (Configuration.Config.Monitoring?.StartMinimized ?? false);

            if (Configuration.Config.HeadlessMode && !hasHeadlessFlag)
            {
                Logging.Warn("HeadlessMode is enabled in config but ignored for interactive launch. Use --headless for tray-only startup.");
            }
            
            if (headlessMode)
            {
                // Headless mode - no main window, only tray icon and services
                Logging.Info("Starting in headless mode (no main window)");
                // Services are still initialized via DI, tray icon is active
            }
            else
            {
                // Create main window with DI
                var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
                
                if (startMinimized)
                {
                    // Start minimized to tray - don't show window but initialize it
                    Logging.Info("Starting minimized to system tray");
                    mainWindow.WindowState = WindowState.Minimized;
                    mainWindow.ShowInTaskbar = false;
                    // Initialize the window (triggers Loaded event for hotkey registration) but keep it hidden
                    mainWindow.Show();
                    mainWindow.Hide();
                }
                else
                {
                    // Show onboarding wizard on first run (before main window). Not during a
                    // navigation cycle: that mode runs unattended, and a modal dialog waiting for a
                    // click would hang it until the CLI's timeout.
                    if (!Configuration.Config.FirstRunCompleted && navCyclePasses is null)
                    {
                        var onboarding = new OmenCore.Views.OnboardingWindow(Configuration.Config, Configuration);
                        onboarding.ShowDialog();
                    }

                    // Time-to-interactive (Pillar 2.1, docs/ROADMAP_v4.2.0.md): from the OS's own
                    // process start time - not from OnStartup's entry, which already excludes CLR
                    // and WPF framework init cost that's just as real to the user - to the window's
                    // first completed render. ContentRendered fires once per window lifetime, so
                    // this can only ever record the true first paint, not a later one.
                    DateTime processStartTimeUtc;
                    using (var currentProcess = Process.GetCurrentProcess())
                    {
                        processStartTimeUtc = currentProcess.StartTime.ToUniversalTime();
                    }
                    mainWindow.ContentRendered += (_, _) =>
                    {
                        StartupTimeline.Mark("first_render");
                        StartupAndNavigationPerformanceTracker.RecordStartupTimeToInteractive(
                            DateTime.UtcNow - processStartTimeUtc);
                    };

                    // Normal startup - show window
                    mainWindow.Show();
                    StartupTimeline.Mark("main_window_shown");

                    if (navCyclePasses is int navPasses)
                    {
                        Logging.Info($"[NavCycle] profiling mode: {navPasses} pass(es) over the visible pages");

                        // After the first render, so the pages being switched between are already
                        // laid out once - otherwise the first pass would measure window bring-up
                        // rather than navigation.
                        mainWindow.ContentRendered += async (_, _) =>
                        {
                            try
                            {
                                await mainWindow.RunNavCycleAsync(navPasses);
                            }
                            catch (Exception navEx)
                            {
                                Logging.Error($"[NavCycle] failed: {navEx}");
                                Environment.ExitCode = 1;
                            }
                            finally
                            {
                                Shutdown();
                            }
                        };
                    }
                }
            }
        }

        /// <summary>
        /// <c>--nav-cycle</c> or <c>--nav-cycle=N</c> (default 3 passes), or null when the flag is
        /// absent. The tab switch cost lives in the WPF window, so the measurement has to be driven
        /// from inside the app; the CLI's `nav` verb starts it this way and reads the report it
        /// writes.
        /// </summary>
        internal static int? ParseNavCyclePasses(System.Collections.Generic.IReadOnlyList<string> args)
        {
            foreach (var arg in args)
            {
                if (!arg.StartsWith("--nav-cycle", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int separator = arg.IndexOf('=');
                return separator > 0 && int.TryParse(arg[(separator + 1)..], out int passes)
                    ? Math.Clamp(passes, 1, 20)
                    : 3;
            }

            return null;
        }

        private void CheckDriverStatus()
        {
            try
            {
                var pawnIoDetected = IsPawnIOAvailable();

                if (!pawnIoDetected)
                {
                    var secureBootEnabled = IsSecureBootEnabled();
                    var memoryIntegrityEnabled = IsMemoryIntegrityEnabled();

                    Logging.Warn("⚠️ PawnIO driver not detected - some hardware-control features may be unavailable");
                    Logging.Info("💡 Fan control may still work via WMI/OGH without a driver backend; MSR-based undervolting/TCC and direct EC access require PawnIO.");

                    if (secureBootEnabled || memoryIntegrityEnabled)
                    {
                        Logging.Info("💡 Windows security features may block legacy drivers. Use the OmenCore installer bundled PawnIO option for Secure Boot compatible EC/MSR access.");
                    }
                    else
                    {
                        Logging.Info("💡 Use the OmenCore installer bundled PawnIO option for full EC/MSR feature support.");
                    }

                    // Prompt user only on first startup if driver missing
                    if (!Configuration.Config.FirstRunCompleted)
                    {
                        Dispatcher.Invoke(PromptDriverInstallation);
                    }
                }
                else
                {
                    Logging.Info("✓ PawnIO driver detected - EC/MSR driver-backed features available");
                }
            }
            catch (Exception ex)
            {
                Logging.Warn($"Driver check failed: {ex.Message}");
            }
        }

        private static bool IsPawnIOAvailable()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
                if (key != null)
                    return true;

                var defaultPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "PawnIO", "PawnIOLib.dll");
                if (System.IO.File.Exists(defaultPath))
                    return true;

                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT * FROM Win32_SystemDriver WHERE Name LIKE '%PawnIO%'");
                return searcher.Get().Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Detect if this is an OMEN Desktop PC (NOT laptop).
        /// Desktop systems use different thermal management and fan control is incompatible.
        /// Returns true ONLY for confirmed HP OMEN desktops, not generic desktops.
        /// </summary>
        private bool IsOmenDesktop()
        {
            try
            {
                bool isHpSystem = false;
                string model = "";
                
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT * FROM Win32_ComputerSystem");
                
                foreach (var obj in searcher.Get())
                {
                    var manufacturer = obj["Manufacturer"]?.ToString() ?? "";
                    model = obj["Model"]?.ToString() ?? "";
                    
                    // Check for HP manufacturer
                    if (manufacturer.Contains("HP", StringComparison.OrdinalIgnoreCase) ||
                        manufacturer.Contains("Hewlett", StringComparison.OrdinalIgnoreCase))
                    {
                        isHpSystem = true;
                        
                        // Check for known OMEN desktop models by name
                        if (model.Contains("25L", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("30L", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("35L", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("40L", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("45L", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("Obelisk", StringComparison.OrdinalIgnoreCase))
                        {
                            Logging.Info($"OMEN Desktop detected by model: {manufacturer} {model}");
                            return true;
                        }
                    }
                }
                
                // Only check chassis type for HP systems with OMEN in the model name
                // This prevents false positives on non-HP desktops or HP laptops
                if (isHpSystem && model.Contains("OMEN", StringComparison.OrdinalIgnoreCase))
                {
                    using var chassisSearcher = new System.Management.ManagementObjectSearcher(
                        "SELECT ChassisTypes FROM Win32_SystemEnclosure");
                    
                    foreach (var obj in chassisSearcher.Get())
                    {
                        if (obj["ChassisTypes"] is ushort[] chassisTypes && chassisTypes.Length > 0)
                        {
                            var chassis = chassisTypes[0];
                            // Desktop chassis types: 3=Desktop, 4=LowProfileDesktop, 5=PizzaBox, 
                            // 6=MiniTower, 7=Tower, 13=AllInOne, 15=SpaceSaving
                            if (chassis == 3 || chassis == 4 || chassis == 5 || chassis == 6 || 
                                chassis == 7 || chassis == 13 || chassis == 15)
                            {
                                Logging.Info($"OMEN Desktop detected by chassis type: {chassis} (model: {model})");
                                return true;
                            }
                        }
                    }
                }
                
                // Not an OMEN desktop - allow the app to continue
                // Non-HP desktops will still work (monitoring mode if fan control fails)
                Logging.Info($"Desktop check passed: not an OMEN desktop (HP={isHpSystem}, Model={model})");
            }
            catch (Exception ex)
            {
                Logging.Warn($"Desktop detection failed: {ex.Message}");
            }
            
            return false;
        }

        private void InitializeTrayIcon()
        {
            _trayIcon = new TaskbarIcon
            {
                IconSource = new System.Windows.Media.Imaging.BitmapImage(
                    new Uri("pack://application:,,,/Assets/OmenCore.ico")),
                ToolTipText = "OmenCore - Gaming Laptop Control\n\nLeft-click: Quick Popup\nDouble-click: Open Dashboard\nRight-click: Menu"
            };
            
            // Retry tray icon visibility after boot (Windows sometimes fails to show icons during login)
            _ = EnsureTrayIconVisibleAsync();

            // Resolved before TrayIconService construction so its NotificationService can be
            // passed straight in (needed for the tray's Recent Notifications submenu).
            var mainViewModel = _serviceProvider?.GetRequiredService<MainViewModel>();

            _trayIconService = new TrayIconService(_trayIcon, ForceShowMainWindow, () => Shutdown(), Configuration, mainViewModel?.Notifications);
            TrayIcon = _trayIconService; // Expose for static access (e.g., SettingsViewModel)
            _trayIcon.TrayLeftMouseUp += (s, e) => _trayIconService?.ShowQuickPopup(); // Quick popup like G-Helper
            _trayIcon.TrayLeftMouseDown += (s, e) => { }; // Handle double-click below
            _trayIcon.TrayMouseDoubleClick += (s, e) => ForceShowMainWindow(); // Full window on double-click

            // Wire up to MainViewModel for monitoring updates and tray actions
            _runtimeStateEngine = _serviceProvider?.GetService<RuntimeStateEngine>();
            if (mainViewModel != null)
            {
                if (_runtimeStateEngine != null)
                {
                    string? lastFanMode = null;
                    string? lastCurvePreset = null;
                    string? lastPerformanceMode = null;
                    bool? lastLinkedMode = null;

                    _runtimeStateEngine.StateChanged += (s, snapshot) =>
                    {
                        var fanModeChanged = !string.Equals(lastFanMode, snapshot.FanMode, StringComparison.OrdinalIgnoreCase);
                        var curveChanged = !string.Equals(lastCurvePreset, snapshot.CurvePresetName, StringComparison.OrdinalIgnoreCase);
                        var performanceChanged = !string.Equals(lastPerformanceMode, snapshot.PerformanceMode, StringComparison.OrdinalIgnoreCase);
                        var linkedChanged = lastLinkedMode != snapshot.IsFanPerformanceLinked;

                        if (fanModeChanged)
                        {
                            _trayIconService?.UpdateFanMode(snapshot.FanMode);
                            lastFanMode = snapshot.FanMode;
                        }

                        if (curveChanged)
                        {
                            _trayIconService?.UpdateCurvePresetName(snapshot.CurvePresetName);
                            lastCurvePreset = snapshot.CurvePresetName;
                        }

                        if (performanceChanged)
                        {
                            _trayIconService?.UpdatePerformanceMode(snapshot.PerformanceMode);
                            lastPerformanceMode = snapshot.PerformanceMode;
                        }

                        if (linkedChanged)
                        {
                            _trayIconService?.UpdateLinkedMode(snapshot.IsFanPerformanceLinked);
                            lastLinkedMode = snapshot.IsFanPerformanceLinked;
                        }

                        var osd = mainViewModel.Osd;
                        if (osd != null)
                        {
                            if (fanModeChanged)
                            {
                                osd.SetFanMode(snapshot.FanMode);
                            }

                            if (performanceChanged)
                            {
                                osd.SetPerformanceMode(snapshot.PerformanceMode);
                                osd.SetCurrentMode(snapshot.PerformanceMode);
                            }
                        }
                    };
                }

                // Wire up tray quick actions to MainViewModel
                _trayIconService.FanModeChangeRequested += mode =>
                {
                    mainViewModel.SetFanModeFromTray(mode);
                };

                _trayIconService.PerformanceModeChangeRequested += mode =>
                {
                    mainViewModel.SetPerformanceModeFromTray(mode);
                };
                
                _trayIconService.QuickProfileChangeRequested += profile =>
                {
                    mainViewModel.ApplyQuickProfileFromTray(profile);
                };

                _trayIconService.MemoryCleanRequested += () =>
                {
                    mainViewModel.CleanMemoryFromTray();
                };
                
                // v2.7.0: GPU Power and Keyboard backlight quick actions
                _trayIconService.GpuPowerChangeRequested += level =>
                {
                    mainViewModel.SetGpuPowerFromTray(level);
                };
                
                _trayIconService.KeyboardBacklightChangeRequested += level =>
                {
                    mainViewModel.SetKeyboardBacklightFromTray(level);
                };
                
                _trayIconService.KeyboardBacklightToggleRequested += () =>
                {
                    mainViewModel.ToggleKeyboardBacklightFromTray();
                };

                _trayIconService.ReportProblemRequested += () =>
                {
                    mainViewModel.Settings?.ExportDiagnosticsCommand.Execute(null);
                };

                SystemControlViewModel? attachedSystemControl = null;
                void AttachSystemControlTraySync(SystemControlViewModel? systemControl)
                {
                    if (systemControl == null || ReferenceEquals(attachedSystemControl, systemControl))
                        return;

                    attachedSystemControl = systemControl;
                    _trayIconService?.SetGpuPowerAvailable(systemControl.GpuPowerBoostAvailable);
                    systemControl.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == nameof(SystemControlViewModel.GpuPowerBoostAvailable))
                            _trayIconService?.SetGpuPowerAvailable(systemControl.GpuPowerBoostAvailable);
                    };
                }

                // Subscribe to MainViewModel mode changes to update tray display
                mainViewModel.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(MainViewModel.CurrentFanMode) ||
                        e.PropertyName == nameof(MainViewModel.CurrentPerformanceMode) ||
                        e.PropertyName == nameof(MainViewModel.ActiveCurvePresetName) ||
                        e.PropertyName == nameof(MainViewModel.IsFanPerformanceLinked))
                    {
                        _runtimeStateEngine?.PublishProjection(
                            mainViewModel.CurrentFanMode,
                            mainViewModel.CurrentPerformanceMode,
                            mainViewModel.ActiveCurvePresetName,
                            mainViewModel.IsFanPerformanceLinked);
                    }
                    else if (e.PropertyName == nameof(MainViewModel.LatestMonitoringSample))
                    {
                        _trayIconService?.UpdateMonitoringSample(mainViewModel.LatestMonitoringSample);
                    }
                    else if (e.PropertyName == nameof(MainViewModel.CurrentGpuPowerLevel))
                    {
                        _trayIconService?.SetGpuPowerLevel(mainViewModel.CurrentGpuPowerLevel);
                    }
                    else if (e.PropertyName == nameof(MainViewModel.CurrentKeyboardBrightness))
                    {
                        _trayIconService?.SetKeyboardBrightness(mainViewModel.CurrentKeyboardBrightness);
                    }
                    else if (e.PropertyName == nameof(MainViewModel.LoadedSystemControl))
                    {
                        AttachSystemControlTraySync(mainViewModel.LoadedSystemControl);
                    }
                };

                // Initial tray sync uses MainViewModel's lightweight state. Avoid forcing
                // Dashboard/SystemControl construction here; those view-models perform
                // heavier provider probes and should load on first UI/user action.
                _runtimeStateEngine?.PublishProjection(
                    mainViewModel.CurrentFanMode,
                    mainViewModel.CurrentPerformanceMode,
                    mainViewModel.ActiveCurvePresetName,
                    mainViewModel.IsFanPerformanceLinked);
                _trayIconService?.UpdateMonitoringSample(mainViewModel.LatestMonitoringSample);
                _trayIconService?.UpdateMonitoringHealth(mainViewModel.HardwareMonitoringService.HealthStatus);
                
                // Hide GPU Power tray submenu when model capability data already says it is unsupported.
                // Exact WMI/EC availability is still resolved when SystemControl is opened or a tray GPU
                // power command explicitly needs that path.
                _trayIconService?.SetGpuPowerAvailable(mainViewModel.IsGpuPowerTrayLikelyAvailable);
                AttachSystemControlTraySync(mainViewModel.LoadedSystemControl);

                mainViewModel.HardwareMonitoringService.HealthStatusChanged += (s, health) =>
                {
                    _trayIconService?.UpdateMonitoringHealth(health);
                };

                // Wire main-window visibility/state changes through MainViewModel so polling
                // cadence ownership stays centralized in RuntimePollingCoordinator.
                void UpdateMonitorCadence()
                {
                    var win = MainWindow;
                    var active = win != null && win.IsVisible && win.WindowState != WindowState.Minimized;

                    // Ultra-low tray-only cadence: no visible window and no active fan curve/hold.
                    var trayOnly = !active;
                    if (trayOnly && mainViewModel.FanService != null)
                    {
                        try { trayOnly = !mainViewModel.FanService.IsCurveOrHoldActive; }
                        catch { /* best-effort */ }
                    }

                    mainViewModel.UpdateMonitoringVisibilityCadence(active, trayOnly);
                    SetRenderModeForWindow(win?.IsVisible == true);
                }

                if (mainViewModel.FanService != null)
                {
                    mainViewModel.FanService.FanActivityStateChanged += (s, active) =>
                    {
                        Dispatcher.InvokeAsync(
                            UpdateMonitorCadence,
                            System.Windows.Threading.DispatcherPriority.Background);
                    };
                }

                // Defer subscription until the window is actually created (it may not exist yet).
                Dispatcher.InvokeAsync(() =>
                {
                    if (MainWindow is Window win)
                    {
                        win.IsVisibleChanged += (s, e) => UpdateMonitorCadence();
                        win.IsVisibleChanged += (s, e) => ReturnMemoryWhenHidden(win);
                        win.StateChanged     += (s, e) => UpdateMonitorCadence();
                        UpdateMonitorCadence(); // Sync initial state
                    }
                }, System.Windows.Threading.DispatcherPriority.Loaded);
            }
            
            // Wire up Stay on Top toggle
            if (_trayIconService != null)
            {
                _trayIconService.StayOnTopChanged += (stayOnTop) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (MainWindow != null)
                        {
                            MainWindow.Topmost = stayOnTop;
                        }
                    });
                };
            }
        }

        /// <summary>
        /// Gives unused heap back to Windows once the window has been in the tray for a few seconds. Without this the
        /// app keeps the heap it grew while the pages were open, for as long as it runs. The collection blocks for some
        /// tens of milliseconds, which nobody sees with the window hidden.
        /// </summary>
        private static async void ReturnMemoryWhenHidden(Window window)
        {
            if (window.IsVisible) return;
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (window.IsVisible) return;
            await Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
        }

        private void TryStartHardwareWorkerBootstrap()
        {
            try
            {
                var disableLhm = Environment.GetEnvironmentVariable("OMENCORE_DISABLE_LHM");
                if (string.Equals(disableLhm, "1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(disableLhm, "true", StringComparison.OrdinalIgnoreCase))
                {
                    Logging.Info("Skipping worker bootstrap because OMENCORE_DISABLE_LHM is enabled");
                    return;
                }

                var existing = Process.GetProcessesByName("OmenCore.HardwareWorker");
                if (existing.Length > 0)
                {
                    Logging.Info($"Hardware worker already running (PID: {existing[0].Id})");
                    return;
                }

                var workerPath = ResolveHardwareWorkerPath();
                if (string.IsNullOrEmpty(workerPath) || !File.Exists(workerPath))
                {
                    if (IsLikelyPortableRuntime())
                    {
                        Logging.Info("Hardware worker bootstrap skipped in portable mode: OmenCore.HardwareWorker.exe not found");
                    }
                    else
                    {
                        Logging.Warn("Hardware worker bootstrap skipped: OmenCore.HardwareWorker.exe not found");
                    }
                    return;
                }

                var orphanTimeoutEnabled = Configuration.Config.HardwareWorkerOrphanTimeoutEnabled;
                var orphanTimeoutMinutes = Math.Clamp(Configuration.Config.HardwareWorkerOrphanTimeoutMinutes, 1, 60);

                var startInfo = new ProcessStartInfo
                {
                    FileName = workerPath,
                    Arguments = $"{Environment.ProcessId} {orphanTimeoutEnabled} {orphanTimeoutMinutes}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                };

                OmenCore.Hardware.HardwareWorkerClient.LimitWorkerMemory(startInfo);
                var started = Process.Start(startInfo);
                if (started != null)
                {
                    Logging.Info($"Hardware worker bootstrap started (PID: {started.Id})");
                }
                else
                {
                    Logging.Warn("Hardware worker bootstrap failed: Process.Start returned null");
                }
            }
            catch (Exception ex)
            {
                Logging.Warn($"Hardware worker bootstrap failed: {ex.Message}");
            }
        }

        private static string? ResolveHardwareWorkerPath()
        {
            try
            {
                var appDir = AppDomain.CurrentDomain.BaseDirectory;
                foreach (var candidate in EnumerateHardwareWorkerCandidates(appDir))
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.Warn($"Hardware worker path resolution failed: {ex.Message}");
            }

            return null;
        }

        private static bool IsLikelyPortableRuntime()
        {
            try
            {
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
            catch
            {
                return true;
            }
        }

        private static IEnumerable<string> EnumerateHardwareWorkerCandidates(string appDir)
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
        
        /// <summary>
        /// Retry tray icon visibility after boot.
        /// Windows sometimes fails to show tray icons created before Explorer is fully ready.
        /// </summary>
        private async Task EnsureTrayIconVisibleAsync()
        {
            // Wait a bit for Windows shell to be ready
            await Task.Delay(3000);
            
            // Force icon visibility refresh by toggling visibility
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_trayIcon != null)
                    {
                        // Toggle visibility to force Windows to re-register the icon
                        var currentVisibility = _trayIcon.Visibility;
                        _trayIcon.Visibility = System.Windows.Visibility.Collapsed;
                        _trayIcon.Visibility = currentVisibility;
                        
                        // Also refresh the icon source to force re-render
                        var icon = _trayIcon.IconSource;
                        _trayIcon.IconSource = null;
                        _trayIcon.IconSource = icon;
                    }
                });
                
                // Additional retry after longer delay for slow boot scenarios
                await Task.Delay(5000);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_trayIcon != null)
                    {
                        _trayIcon.Visibility = System.Windows.Visibility.Collapsed;
                        _trayIcon.Visibility = System.Windows.Visibility.Visible;
                    }
                });
            }
            catch (Exception ex)
            {
                Logging.Warn($"Tray icon refresh failed: {ex.Message}");
            }
        }

        private void ShowMainWindow()
        {
            // Suppress window activation during remote session changes (e.g., RDP)
            // This prevents the window from popping up when user connects to another PC via RDP
            if (ShouldSuppressWindowActivation)
            {
                Logging.Debug("Window activation suppressed (remote session state change)");
                return;
            }
            
            ActivateMainWindow();
        }
        
        /// <summary>
        /// Force-show the main window, bypassing remote session suppression.
        /// Used for explicit user actions (tray double-click, context menu "Open Dashboard").
        /// </summary>
        private void ForceShowMainWindow()
        {
            ActivateMainWindow();
        }
        
        private void ActivateMainWindow()
        {
            var mainWindow = MainWindow;
            if (mainWindow != null)
            {
                // Restore taskbar visibility when showing from tray
                mainWindow.ShowInTaskbar = true;
                
                if (!mainWindow.IsVisible)
                {
                    mainWindow.Show();
                }
                if (mainWindow.WindowState == WindowState.Minimized)
                {
                    mainWindow.WindowState = WindowState.Normal;
                }
                mainWindow.Activate();
                mainWindow.Focus();
            }
        }
        
        /// <summary>
        /// Handle Windows session state changes (RDP connect/disconnect, lock/unlock, etc.)
        /// This prevents the window from being activated when the user starts an RDP session.
        /// </summary>
        private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.RemoteConnect:
                    _isInRemoteSession = true;
                    Logging.Debug($"Session switch: {e.Reason} - suppressing window activation");
                    break;
                    
                case SessionSwitchReason.RemoteDisconnect:
                    _isInRemoteSession = false;
                    _lastSessionUnlock = DateTime.Now;
                    Logging.Debug($"Session switch: {e.Reason} - grace period started");
                    break;
                    
                case SessionSwitchReason.SessionLock:
                    _isInRemoteSession = true;
                    Logging.Debug($"Session switch: {e.Reason} - suppressing window activation");
                    break;
                    
                case SessionSwitchReason.SessionUnlock:
                    _isInRemoteSession = false;
                    _lastSessionUnlock = DateTime.Now;
                    Logging.Debug($"Session switch: {e.Reason} - grace period started");
                    break;
                    
                case SessionSwitchReason.ConsoleConnect:
                case SessionSwitchReason.ConsoleDisconnect:
                    // Console connect/disconnect also happen during RDP - suppress briefly
                    _lastSessionUnlock = DateTime.Now;
                    Logging.Debug($"Session switch: {e.Reason} - grace period started");
                    break;
                    
                default:
                    Logging.Debug($"Session switch: {e.Reason}");
                    break;
            }
        }

        private void PromptDriverInstallation()
        {
            var recommendedBackend = "PawnIO (bundled with installer builds)";

            var result = MessageBox.Show(
                "Some hardware-control features require a driver backend.\n\n" +
                "Depending on your system, you can use:\n" +
                "• PawnIO (Secure Boot compatible)\n" +
                "• WMI-only mode (monitoring and many controls still work)\n\n" +
                "Without a supported driver backend, these features may be disabled:\n" +
                "• Direct EC fan control (some models)\n" +
                "• CPU undervolting and TCC offset (Intel MSR)\n\n" +
                $"Recommended: {recommendedBackend}\n\n" +
                "Use the OmenCore installer to add PawnIO, or continue without driver-dependent features.",
                "Optional Driver Backend - OmenCore",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            // Mark first run as completed after showing prompt
            Configuration.Config.FirstRunCompleted = true;
            Configuration.Save(Configuration.Config);

            _ = result;
        }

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

        private void ConfigureServices(IServiceCollection services)
        {
            // Register ViewModels (MainViewModel still creates most services internally —
            // this is being moved incrementally onto the DI container one field at a time,
            // see ROADMAP_v4.0.0.md Phase B. Each service registered here is optional from
            // MainViewModel's perspective: its constructor parameter defaults to null and
            // falls back to manual construction, so this list can grow independently of
            // MainViewModel without a coordinated two-sided change.)
            services.AddSingleton(_ => new SystemRestoreService(Logging));
            services.AddSingleton(_ => new OmenGamingHubCleanupService(Logging));
            services.AddSingleton(_ => new NotificationService(Logging));
            services.AddSingleton(_ => new SystemInfoService(Logging));
            services.AddSingleton(_ => new AutoUpdateService(Logging));
            services.AddSingleton(_ => new BiosUpdateService(Logging));
            services.AddSingleton(_ => new TelemetryService(Logging, Configuration));
            services.AddSingleton(_ => new SystemOptimizationService(Logging));
            services.AddSingleton(sp => new GpuSwitchService(Logging, sp.GetRequiredService<HpWmiBios>()));
            services.AddSingleton(_ => new ProcessMonitoringService(Logging));
            services.AddSingleton(_ => new HotkeyService(Logging));
            services.AddSingleton(_ => new OmenKeyService(Logging, Configuration));
            services.AddSingleton(sp => new GameProfileService(Logging, sp.GetRequiredService<ProcessMonitoringService>(), Configuration));
            services.AddSingleton(_ => new RuntimeEcOperationCoordinator(Logging));
            services.AddSingleton(_ => new HpWmiBios(Logging));
            services.AddSingleton(_ => new OghServiceProxy(Logging));
            services.AddSingleton(sp => new ThermalMonitoringService(Logging, sp.GetRequiredService<NotificationService>()));
            services.AddSingleton(_ => new ConflictDetectionService(Logging));
            services.AddSingleton(_ => new HardwareBringup(Logging, Configuration.Config));

            services.AddSingleton<RuntimeStateEngine>();
            services.AddSingleton<MainViewModel>();

            // Register Views
            services.AddTransient<MainWindow>();
        }

        /// <summary>
        /// Try to acquire a mutex to ensure only one instance of OmenCore runs at a time.
        /// </summary>
        private static bool AcquireSingleInstance()
        {
            try
            {
                _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
                if (!createdNew)
                {
                    // Another instance is already running
                    _singleInstanceMutex?.Dispose();
                    _singleInstanceMutex = null;
                    return false;
                }
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                // The global name is owned by a copy in another user's session. Fall back to the
                // per-session name so this user still gets one instance.
                try
                {
                    _singleInstanceMutex = new Mutex(true, SessionMutexName, out bool createdNew);
                    if (!createdNew)
                    {
                        _singleInstanceMutex?.Dispose();
                        _singleInstanceMutex = null;
                        return false;
                    }
                    return true;
                }
                catch (Exception)
                {
                    // If mutex creation fails, allow the app to run anyway
                    return true;
                }
            }
            catch (Exception)
            {
                // If mutex creation fails, allow the app to run anyway
                return true;
            }
        }
        
        /// <summary>
        /// Attempts to bring an existing instance of OmenCore to the front.
        /// Uses window enumeration to find and activate the existing window.
        /// </summary>
        private static void BringExistingInstanceToFront()
        {
            try
            {
                var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
                foreach (var process in System.Diagnostics.Process.GetProcessesByName(currentProcess.ProcessName))
                {
                    if (process.Id != currentProcess.Id && process.MainWindowHandle != IntPtr.Zero)
                    {
                        // Found another instance with a window - bring it to front
                        NativeMethods.SetForegroundWindow(process.MainWindowHandle);
                        
                        // If minimized, restore it
                        if (NativeMethods.IsIconic(process.MainWindowHandle))
                        {
                            NativeMethods.ShowWindow(process.MainWindowHandle, NativeMethods.SW_RESTORE);
                        }
                        return;
                    }
                }
                
                // No window found - the other instance might be minimized to tray
                // Post a message to show the window (using registered window message)
                var hwnd = NativeMethods.FindWindow(null, "OmenCore");
                if (hwnd != IntPtr.Zero)
                {
                    NativeMethods.SetForegroundWindow(hwnd);
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                }
            }
            catch
            {
                // Silently fail - the message box fallback was already removed
            }
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            Logging.Info($"Windows is ending the session ({e.ReasonSessionEnding}); OmenCore will exit.");
            // Windows often ends the process before OnExit gets its turn, so the fans are handed back here.
            _sessionSentinel?.MarkExitStarted();
            try
            {
                _serviceProvider?.GetService<MainViewModel>()?.HandBackFansForSessionEnd();
            }
            catch (Exception ex)
            {
                Logging.Warn($"Handing the fans back at session end failed: {ex.Message}");
            }
            base.OnSessionEnding(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // A helper run started nothing, so it must stop nothing. The fan watchdog task runs every five
            // minutes, and the worker stop below finds the worker by name: it ended the running app's worker
            // each time, which was then started again.
            if (!_isMainInstance)
            {
                Logging.Dispose();
                base.OnExit(e);
                return;
            }

            _sessionSentinel?.MarkExitStarted();
            // The fans go back to BIOS control in MainViewModel.Dispose below (FanService.Dispose).
            Logging.Info("OmenCore shutting down (restoring fans to auto control)...");

            // Unsubscribe from session switch events
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            
            _trayIconService?.Dispose();
            _trayIcon?.Dispose();
            
            // Dispose MainViewModel to properly clean up services and restore fan control
            try
            {
                var mainViewModel = _serviceProvider?.GetService<MainViewModel>();
                mainViewModel?.Dispose();
            }
            catch (Exception ex)
            {
                Logging.Warn($"[App] OnExit: MainViewModel.Dispose() failed: {ex.Message}");
            }

            // Backstop. The dispose chain above reaches HardwareWorkerClient only through
            // WmiBiosMonitor's temp-fallback monitor, but the app also starts a worker itself in
            // TryStartHardwareWorkerBootstrap — so a worker can outlive a chain that was never
            // built or that threw partway. A worker still alive here has no parent left to
            // reconnect to; it would keep polling hardware for the whole orphan timeout after the
            // user quit. The worker only survives a *crash* on purpose, and OnExit is not one.
            try
            {
                if (!HardwareWorkerClient.StopWorkerProcessBlocking(msg => Logging.Info($"[App] OnExit: {msg}")))
                {
                    Logging.Warn("[App] OnExit: hardware worker may still be running");
                }
            }
            catch (Exception ex)
            {
                Logging.Warn($"[App] OnExit: hardware worker shutdown failed: {ex.Message}");
            }

            // Release single instance mutex
            if (_singleInstanceMutex != null)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                    _singleInstanceMutex.Dispose();
                }
                catch (Exception ex)
                {
                    Logging.Warn($"[App] OnExit: single-instance mutex release failed: {ex.Message}");
                }
            }
            
            Logging.Info("OmenCore shutdown complete");
            _sessionSentinel?.MarkCleanExit();
            _sessionSentinel?.Dispose();
            Logging.Dispose();
            base.OnExit(e);
        }

        private static class NativeMethods
        {
            public const uint GENERIC_READ = 0x80000000;
            public const uint FILE_SHARE_READ = 0x00000001;
            public const uint FILE_SHARE_WRITE = 0x00000002;
            public const uint OPEN_EXISTING = 3;
            public const int SW_RESTORE = 9;

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);
            
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            public static extern bool SetForegroundWindow(IntPtr hWnd);
            
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            public static extern bool IsIconic(IntPtr hWnd);
            
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
            
            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            public static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // UCEERR_RENDERTHREADFAILURE: WPF render channel corrupted by RTSS/D3D hooks.
            // Do NOT shut down — mark handled, switch to software rendering, and notify the user.
            if (e.Exception is System.Runtime.InteropServices.COMException comEx
                && comEx.HResult == UCEERR_RENDERTHREADFAILURE)
            {
                e.Handled = true;
                Logging.ErrorWithContext(
                    component: "App",
                    operation: "DispatcherUnhandledException.RenderThreadFailure",
                    message: "Render-thread failure (UCEERR_RENDERTHREADFAILURE) — likely caused by RTSS/D3D overlay hooks",
                    ex: e.Exception);

                // Activate software rendering for the remainder of this session so the crash stops.
                try
                {
                    EnableSoftwareRendering();
                }
                catch (Exception renderFallbackEx)
                {
                    Logging.Warn($"Failed to enable software rendering after render-thread failure: {renderFallbackEx.Message}");
                }

                bool rtssRunning = IsRtssRunning();
                string detail = rtssRunning
                    ? "RivaTuner Statistics Server (RTSS) is running and its D3D hooks have corrupted OmenCore's render thread."
                    : "A D3D/DXGI overlay hook (possibly RTSS, an overlay tool, or a game anti-cheat) has corrupted OmenCore's render thread.";

                MessageBox.Show(
                    $"{detail}\n\n" +
                    "OmenCore has switched to software rendering for this session to prevent further crashes.\n\n" +
                    "To permanently fix this:\n" +
                    "  • Close RTSS / MSI Afterburner overlay before starting OmenCore, OR\n" +
                    "  • Enable 'Software Rendering' in OmenCore Settings → General\n\n" +
                    "OmenCore will continue running. Restart the app for full GPU-accelerated rendering once the overlay is closed.",
                    "OmenCore — Render Conflict Detected",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (FontRecovery.TryRecover(e.Exception, Logging))
            {
                e.Handled = true;
                return;
            }

            Logging.ErrorWithContext(
                component: "App",
                operation: "DispatcherUnhandledException",
                message: "Unhandled UI thread exception",
                ex: e.Exception);
            // Log full stack trace separately so crash reports are diagnosable without a debugger.
            // BuildContextPayload only logs ex.Message; the stack trace is the critical missing piece.
            Logging.Error($"[CrashTrace] {e.Exception.GetType().FullName}: {e.Exception.Message}\n{e.Exception.StackTrace}");
            if (e.Exception.InnerException != null)
            {
                Logging.Error($"[CrashTrace.Inner] {e.Exception.InnerException.GetType().FullName}: {e.Exception.InnerException.Message}\n{e.Exception.InnerException.StackTrace}");
            }
            e.Handled = true;
            ShowFatalDialog(e.Exception, false);
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                // Special handling for NVML/GPU driver crashes
                bool isNvmlCrash = ex is AccessViolationException || 
                                   ex.StackTrace?.Contains("NvidiaML") == true ||
                                   ex.StackTrace?.Contains("nvml.dll") == true ||
                                   ex.StackTrace?.Contains("NvidiaGpu") == true;
                
                if (isNvmlCrash)
                {
                    Logging.ErrorWithContext(
                        component: "App",
                        operation: "DomainUnhandledException.NvmlCrash",
                        message: "NVIDIA NVML driver crash detected! This is a known driver issue during high GPU load. Try updating your NVIDIA drivers.",
                        ex: ex);
                }
                else
                {
                    Logging.ErrorWithContext(
                        component: "App",
                        operation: "DomainUnhandledException",
                        message: "Unhandled AppDomain exception",
                        ex: ex);
                }
                
                Logging.Error($"[CrashTrace] {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}");
                if (ex.InnerException != null)
                {
                    Logging.Error($"[CrashTrace.Inner] {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}\n{ex.InnerException.StackTrace}");
                }
                ShowFatalDialog(ex, isNvmlCrash);
            }
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            var flattened = e.Exception?.Flatten();

            // Log all unobserved task exceptions
            Logging.ErrorWithContext(
                component: "App",
                operation: "TaskScheduler.UnobservedTaskException",
                message: "Unobserved task exception",
                ex: flattened ?? e.Exception);

            if (flattened != null)
            {
                foreach (var inner in flattened.InnerExceptions)
                {
                    Logging.Error($"Unobserved task inner exception: {inner.GetType().Name}: {inner.Message}", inner);
                }
            }
            
            // Mark as observed to prevent crash
            e.SetObserved();
            
            // Only show fatal dialog for truly fatal errors, not connection failures
            bool IsNonFatalAsyncException(Exception? ex)
            {
                if (ex == null)
                {
                    return false;
                }

                if (ex is System.Net.Sockets.SocketException ||
                    ex is System.IO.IOException ||
                    ex is System.TimeoutException ||
                    ex is OperationCanceledException ||
                    ex is TaskCanceledException)
                {
                    return true;
                }

                // WPF cross-thread InvalidOperationExceptions are identified by stack trace and
                // target-site type name — both locale-safe signals. The English string match
                // ("different thread") was removed in STEP-03: it was locale-dependent and masked
                // the root-cause bug on English Windows while crashing on all other locales (GH-#109).
                if (ex is InvalidOperationException &&
                    (ex.StackTrace?.Contains("System.Windows.Threading.Dispatcher", StringComparison.Ordinal) == true ||
                     ex.TargetSite?.DeclaringType?.FullName?.StartsWith("System.Windows.", StringComparison.Ordinal) == true))
                {
                    return true;
                }

                return false;
            }

            var innerExceptions = flattened?.InnerExceptions;
            if (innerExceptions != null && innerExceptions.Count > 0)
            {
                if (innerExceptions.All(IsNonFatalAsyncException))
                {
                    Logging.Warn($"Non-fatal async error (suppressed): {string.Join(" | ", innerExceptions.Select(x => x.Message))}");
                    return;
                }
            }

            var innerException = flattened?.InnerException ?? e.Exception?.InnerException;
            if (IsNonFatalAsyncException(innerException))
            {
                // These are non-fatal connection/IO errors - just log them
                var suppressedMessage = innerException?.Message ?? "Unknown non-fatal async error";
                Logging.Warn($"Non-fatal async error (suppressed): {suppressedMessage}");
                return;
            }
            
            // Show dialog for other serious errors
            if (flattened != null)
            {
                ShowFatalDialog(flattened, false);
            }
            else if (e.Exception != null)
            {
                ShowFatalDialog(e.Exception, false);
            }
        }

        private static void ShowFatalDialog(Exception ex, bool isNvmlCrash = false)
        {
            // Ensure we're on the UI thread
            if (Current?.Dispatcher.CheckAccess() == false)
            {
                Current.Dispatcher.Invoke(() => ShowFatalDialog(ex, isNvmlCrash));
                return;
            }
            
            string message;
            if (isNvmlCrash)
            {
                message = $"OmenCore crashed due to an NVIDIA driver issue.\n\n" +
                          $"This is a known issue with NVML (NVIDIA Management Library) during high GPU load " +
                          $"such as gaming or benchmarks.\n\n" +
                          $"Recommendation: Update your NVIDIA drivers to the latest version.\n\n" +
                          $"Error: {ex.Message}";
            }
            else
            {
                message = $"OmenCore hit an unexpected error:\n{ex.Message}\n\nSee %LOCALAPPDATA%\\OmenCore for full logs.";
            }
            
            MessageBox.Show(message, "OmenCore Crash", MessageBoxButton.OK, MessageBoxImage.Error);
            Current?.Shutdown();
        }
    }
}
