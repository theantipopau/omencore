using FluentAssertions;
using OmenCore.Services.BloatwareManager;
using Xunit;

namespace OmenCoreApp.Tests.Services
{
    public class BloatwareUninstallCommandTests
    {
        [Fact]
        public void MsiInstallSwitch_BecomesSilentUninstall()
        {
            var (file, args) = BloatwareManagerService.ParseWin32UninstallCommand("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}");
            file.Should().Be("msiexec.exe");
            args.Should().Contain("/X{11111111-2222-3333-4444-555555555555}").And.Contain("/qn");
        }

        [Fact]
        public void QuotedExe_GetsGenericSilentSwitches_WhenNotVendorQuiet()
        {
            var (file, args) = BloatwareManagerService.ParseWin32UninstallCommand(@"""C:\Program Files\HP\uninst.exe""");
            file.Should().Be(@"C:\Program Files\HP\uninst.exe");
            args.Should().Contain("/S");
        }

        [Fact]
        public void VendorQuietCommand_IsUsedVerbatim()
        {
            var (file, args) = BloatwareManagerService.ParseWin32UninstallCommand(
                @"""C:\Program Files\HP\uninst.exe"" --mode unattended", isQuietCommand: true);
            file.Should().Be(@"C:\Program Files\HP\uninst.exe");
            args.Should().Be("--mode unattended");
        }

        [Fact]
        public void UnquotedPathWithSpaces_SplitsAtExe()
        {
            var (file, args) = BloatwareManagerService.ParseWin32UninstallCommand(@"C:\Program Files\HP\uninst.exe -remove", isQuietCommand: true);
            file.Should().Be(@"C:\Program Files\HP\uninst.exe");
            args.Should().Be("-remove");
        }

        [Fact]
        public void AppxInstallLocationQuery_SearchesByNameAndSelectsTheExactPackage()
        {
            // Get-AppxPackage -Name never matches a PackageFullName.
            const string fullName = "Contoso.O'App_1.2.3.0_x64__8wekyb3d8bbwe";

            BloatwareManagerService.BuildAppxInstallLocationQuery(fullName).Should().Be(
                "(Get-AppxPackage -Name 'Contoso.O''App' | " +
                "Where-Object PackageFullName -eq 'Contoso.O''App_1.2.3.0_x64__8wekyb3d8bbwe').InstallLocation");
        }
    }
}
