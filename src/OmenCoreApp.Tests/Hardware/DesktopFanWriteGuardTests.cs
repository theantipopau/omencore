using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Services;
using Xunit;

namespace OmenCoreApp.Tests.Hardware
{
    /// <summary>
    /// Uninstalling 5.0.4 wrote fan level 20/20 to an OMEN 45L (8A96), because --restore-fans never builds the
    /// capabilities that carry the desktop fan write block.
    /// </summary>
    public class DesktopFanWriteGuardTests
    {
        [Theory]
        [InlineData("OMEN by HP 45L Gaming Desktop GT22-1xxx", 3, true)]
        [InlineData("OMEN by HP 45L Gaming Desktop GT22-1xxx", 0, true)]   // chassis missing: the name is enough
        [InlineData("OMEN 35L Gaming", 0, true)]
        [InlineData("HP OMEN Obelisk 875", 0, true)]
        [InlineData("Unknown", 7, true)]                                    // name missing: the chassis is enough
        [InlineData("Unknown", 0x83, true)]                                 // chassis-lock bit set
        [InlineData("Victus by HP Gaming Laptop 16-s0xxx", 10, false)]
        [InlineData("OMEN by HP Laptop 16-k0025la", 10, false)]            // "25l" inside a laptop SKU
        [InlineData(null, 0, false)]                                        // unknown: a laptop must still get Max released
        public void IsDesktop_BlocksDesktopsOnly(string? model, int enclosure, bool expected) =>
            DesktopFanWriteGuard.IsDesktop(model, enclosure).Should().Be(expected);

        [Theory]
        [InlineData(0x2Eu, true)]   // set level
        [InlineData(0x1Au, true)]   // set mode
        [InlineData(0x27u, true)]   // set max
        [InlineData(0x2Du, false)]  // get level
        [InlineData(0x26u, false)]  // get max
        [InlineData(0x23u, false)]  // temperature
        public void IsFanWrite_CoversTheWritesAndNoReads(uint commandType, bool expected)
        {
            HpWmiBios.IsFanWrite(HpWmiBios.BiosCmd.Default, commandType).Should().Be(expected);
            HpWmiBios.IsFanWrite(HpWmiBios.BiosCmd.Keyboard, commandType).Should().BeFalse("other command classes reuse the numbers");
        }

        [Fact]
        public async Task FanVerification_WhenBlocked_StopsBeforeAnyWrite()
        {
            var service = new FanVerificationService(null, null, new LoggingService(), () => true);

            var result = await service.ApplyAndVerifyFanSpeedAsync(0, 50, CancellationToken.None);

            result.WmiCallSucceeded.Should().BeFalse();
            result.ErrorMessage.Should().Contain("desktops");
        }

        private sealed class WorkingEcAccess : IEcAccess
        {
            public bool Initialize(string devicePath) => true;
            public bool IsAvailable => true;
            public byte ReadByte(ushort address) => 0x10;
            public void WriteByte(ushort address, byte value) => throw new System.InvalidOperationException("no EC write expected");
            public void Dispose() { }
        }

        [Theory]
        [InlineData(true, "EC Access (PawnIO)")]
        [InlineData(false, "None")] // 8DD0 (#299): the EC driver works, but its fans are not on the legacy registers
        public void FanBoost_UsesTheEc_OnlyWhereTheBoardSupportsIt(bool supported, string expected)
        {
            var logging = new LoggingService();
            var service = new FanCleaningService(logging, new WorkingEcAccess(), new SystemInfoService(logging), ecFanControlSupported: supported);

            service.ActiveBackendName.Should().Be(expected);
        }

        [Fact]
        public void FanBoost_WhenBlocked_IsNotSupported()
        {
            var logging = new LoggingService();
            var service = new FanCleaningService(logging, null, new SystemInfoService(logging), fanWritesBlocked: () => true);

            service.IsSupported.Should().BeFalse();
        }
    }
}
