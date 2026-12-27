using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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

            // Localized fork: the tab headers are {x:Static loc:Strings.Key} bindings. The canonical
            // English values of those keys are what SettingsTabs stores, so resolve each key through
            // the neutral (English) catalog before comparing order and names.
            var locKeys = Regex.Matches(xaml, "<TabItem Header=\"\\{x:Static loc:Strings\\.(\\w+)\\}\"").Select(m => m.Groups[1].Value).ToArray();
            if (locKeys.Length == 0)
            {
                // Upstream form: literal headers.
                var headers = Regex.Matches(xaml, "<TabItem Header=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
                headers.Should().Equal(SettingsViewModel.SettingsTabs);
                return;
            }

            var english = ReadNeutralCatalog(dir);
            var headersEn = locKeys.Select(k => english.TryGetValue(k, out var v) ? v : k).ToArray();
            headersEn.Should().Equal(SettingsViewModel.SettingsTabs);
        }

        private static Dictionary<string, string> ReadNeutralCatalog(DirectoryInfo repoRoot)
        {
            var path = Path.Combine(repoRoot.FullName, "src", "OmenCoreApp", "Localization", "Strings.resx");
            XNamespace none = XNamespace.None;
            return XDocument.Load(path)
                .Root!
                .Elements(none + "data")
                .ToDictionary(
                    element => element.Attribute("name")!.Value,
                    element => element.Element(none + "value")?.Value ?? string.Empty);
        }
    }
}
