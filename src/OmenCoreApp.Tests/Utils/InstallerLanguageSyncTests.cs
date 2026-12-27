using System.Globalization;
using FluentAssertions;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// R47 tests for the app language → Inno [Languages] entry mapping used to keep the uninstall
    /// registry entry ("Inno Setup: Language") in step with the app's UI language. unins000.exe
    /// renders its confirmation and progress pages in that language, so the mapping must stay in
    /// sync with the installer/OmenCoreInstaller.iss [Languages] names (english/russian/turkish/
    /// chinesesimplified). Languages the installer does not ship leave the value untouched.
    /// </summary>
    public class InstallerLanguageSyncTests
    {
        [Theory]
        [InlineData("en", "english")]
        [InlineData("ru", "russian")]
        [InlineData("tr", "turkish")]
        [InlineData("zh", "chinesesimplified")]
        public void ToInstallerLanguageName_MapsEveryShippedInstallerLanguage(string code, string expected)
        {
            InstallerLanguageSync.ToInstallerLanguageName(CultureInfo.GetCultureInfo(code))
                .Should().Be(expected);
        }

        [Fact]
        public void ToInstallerLanguageName_NeutralChinese_MapsToChinesesimplified()
        {
            InstallerLanguageSync.ToInstallerLanguageName(CultureInfo.GetCultureInfo("zh-CN"))
                .Should().Be("chinesesimplified");
        }

        [Theory]
        [InlineData("fr")]
        [InlineData("de")]
        [InlineData("ja")]
        public void ToInstallerLanguageName_UnshippedLanguage_ReturnsNull(string code)
        {
            InstallerLanguageSync.ToInstallerLanguageName(CultureInfo.GetCultureInfo(code))
                .Should().BeNull();
        }
    }
}
