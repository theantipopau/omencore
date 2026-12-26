using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace OmenCoreApp.Tests.Resources
{
    /// <summary>A screen reader needs a name on controls whose content is an icon, a panel or an input box.</summary>
    public class AccessibleNamesTests
    {
        private static readonly string[] Interactive = { "Button", "ToggleButton", "TextBox", "ComboBox", "ListBox", "CheckBox", "Slider" };

        [Theory]
        [InlineData("SystemOptimizerView.xaml")]
        [InlineData("GameProfileManagerView.xaml")]
        [InlineData("GameLibraryView.xaml")]
        [InlineData("QuickPopupWindow.xaml")]
        public void EveryInteractiveControl_HasAName(string file)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "OmenCore.sln"))) dir = dir.Parent;
            var xaml = XDocument.Load(Path.Combine(dir!.FullName, "src", "OmenCoreApp", "Views", file), LoadOptions.SetLineInfo);

            xaml.Descendants()
                .Where(e => Interactive.Contains(e.Name.LocalName))
                .Where(e => e.Attribute("AutomationProperties.Name") == null && !(e.Attribute("Content")?.Value.Any(c => c is >= 'A' and <= 'z') ?? false))
                .Select(e => $"{e.Name.LocalName} at line {((System.Xml.IXmlLineInfo)e).LineNumber}")
                .Should().BeEmpty();
        }
    }
}
