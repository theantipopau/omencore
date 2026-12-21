using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using OmenCore.ViewModels;
using Xunit;

namespace OmenCoreApp.Tests.ViewModels
{
    /// <summary>A search result opens its tab by index, so the names and order must match SettingsView.xaml.</summary>
    public class SettingsSearchCatalogTests
    {
        [Fact]
        public void EveryResult_NamesARealTab()
        {
            SettingsViewModel._searchCatalog.Select(e => e.TabName)
                .Should().OnlyContain(t => SettingsViewModel.SettingsTabs.Contains(t));
        }

        [Fact]
        public void TabOrder_MatchesTheView()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "OmenCore.sln"))) dir = dir.Parent;
            if (dir == null) return;

            var xaml = File.ReadAllText(Path.Combine(dir.FullName, "src", "OmenCoreApp", "Views", "SettingsView.xaml"));
            var headers = Regex.Matches(xaml, "<TabItem Header=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();

            headers.Should().Equal(SettingsViewModel.SettingsTabs);
        }
    }
}
