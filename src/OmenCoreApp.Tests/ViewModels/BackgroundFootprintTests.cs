using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Interop;
using FluentAssertions;
using OmenCore;
using OmenCore.Hardware;
using OmenCore.Services;
using OmenCore.ViewModels;
using Xunit;

namespace OmenCoreApp.Tests.ViewModels
{
    /// <summary>What may run, and what must stop, while the main window is hidden.</summary>
    public class BackgroundFootprintTests
    {
        [Theory]
        [InlineData(true, false, RenderMode.Default)]
        [InlineData(false, false, RenderMode.SoftwareOnly)]
        [InlineData(true, true, RenderMode.SoftwareOnly)] // RTSS or the user's setting wins
        [InlineData(false, true, RenderMode.SoftwareOnly)]
        public void RenderMode_ReleasesTheGraphicsDeviceOnlyWhileHidden(bool visible, bool required, RenderMode expected)
        {
            App.RenderModeForWindow(visible, required).Should().Be(expected);
        }

        [Fact]
        public void WindowVisibility_SwitchesDashboardDataOnAndOff()
        {
            using var logging = new LoggingService();
            var main = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            var dashboard = (DashboardViewModel)RuntimeHelpers.GetUninitializedObject(typeof(DashboardViewModel));
            Set(main, "_logging", logging);
            Set(main, "_dashboard", dashboard);
            Set(dashboard, "_sampleUpdateLock", new object());
            Set(dashboard, "_telemetryProjectionEnabled", true);

            main.UpdateMonitoringVisibilityCadence(uiWindowActive: false, trayOnly: true);
            Get(dashboard, "_telemetryProjectionEnabled").Should().Be(false, "nobody sees it in the tray");

            main.UpdateMonitoringVisibilityCadence(uiWindowActive: true, trayOnly: false);
            Get(dashboard, "_telemetryProjectionEnabled").Should().Be(true, "the sidebar shows it on every tab");
        }

        [Fact]
        public void MonitoringPage_DoesNotSwitchOffDataTheSidebarUses()
        {
            Source("Controls", "HardwareMonitoringDashboard.xaml.cs")
                .Should().NotContain("SetTelemetryProjectionEnabled",
                    "leaving the page froze the sidebar temperatures at their last value");
        }

        [Fact]
        public void HelperRun_ExitsBeforeStoppingTheWorker()
        {
            // --watchdog runs every five minutes next to the running app; its exit must not stop that app's worker.
            var app = Source("App.xaml.cs");
            var exit = app.Substring(app.IndexOf("protected override void OnExit", StringComparison.Ordinal));
            var guard = exit.IndexOf("if (!_isMainInstance)", StringComparison.Ordinal);

            guard.Should().BePositive();
            guard.Should().BeLessThan(exit.IndexOf("StopWorkerProcessBlocking", StringComparison.Ordinal));
            app.IndexOf("_isMainInstance = true;", StringComparison.Ordinal)
                .Should().BeGreaterThan(app.IndexOf("if (!AcquireSingleInstance())", StringComparison.Ordinal));
        }

        private static FieldInfo Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

        private static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);

        private static object? Get(object target, string name) => Field(target, name).GetValue(target);

        private static string Source(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "OmenCore.sln"))) dir = dir.Parent;
            dir.Should().NotBeNull();
            return File.ReadAllText(Path.Combine(dir!.FullName, "src", "OmenCoreApp", Path.Combine(parts)));
        }
    }
}
