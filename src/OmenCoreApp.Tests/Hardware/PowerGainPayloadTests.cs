using FluentAssertions;
using OmenCore.Hardware;
using Xunit;

namespace OmenCoreApp.Tests.Hardware
{
    /// <summary>
    /// Default 0x29 power gain: only the concurrent byte moves, only where the firmware declares a base budget,
    /// and never when the two-byte-PL4 flag makes the layout unknown.
    /// </summary>
    public class PowerGainPayloadTests
    {
        // 8D3F / 8E71 system-design replies from Ohman owner reports: byte 4 = 0x03, byte 8 = 45 W.
        private static readonly byte[] Omen16Am = { 0xE6, 0x00, 0x35, 0x01, 0x03, 0xC8, 0x01, 0x0D, 0x2D, 0x13, 0x00, 0x00 };

        private static HpWmiBios.SystemDesignData? Decode(byte[] data) => HpWmiBios.DecodeSystemDesignData(data);

        [Theory]
        [InlineData(0, 45)]
        [InlineData(10, 55)]
        [InlineData(15, 60)]
        [InlineData(40, 60)]   // clamped to +15
        [InlineData(-5, 45)]   // clamped to +0
        public void SetsOnlyTheConcurrentByte(int gain, int expectedWatts)
        {
            HpWmiBios.BuildPowerGainPayload(Decode(Omen16Am), gain)
                .Should().Equal(0xFF, 0xFF, 0xFF, (byte)expectedWatts);
        }

        [Fact]
        public void NoBaseBudget_IsNotOffered()
        {
            var noBase = (byte[])Omen16Am.Clone();
            noBase[8] = 0;
            HpWmiBios.BuildPowerGainPayload(Decode(noBase), 5).Should().BeNull();
        }

        [Fact]
        public void TwoBytePl4Flag_IsRefused()
        {
            var twoByte = (byte[])Omen16Am.Clone();
            twoByte[4] |= 0x10;
            HpWmiBios.BuildPowerGainPayload(Decode(twoByte), 5).Should().BeNull();
        }

        [Fact]
        public void NoSystemDesignData_IsRefused()
        {
            HpWmiBios.BuildPowerGainPayload(null, 5).Should().BeNull();
        }
    }
}
