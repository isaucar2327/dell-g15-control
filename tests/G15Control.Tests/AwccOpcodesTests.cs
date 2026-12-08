using G15Control.Core.Constants;
using Xunit;

namespace G15Control.Tests;

public sealed class AwccOpcodesTests
{
    [Fact]
    public void UnpackCounts_MatchesDellG15_5530_LiveHardwareOutput()
    {
        var counts = AwccOpcodes.UnpackCounts(0x04000202u);

        Assert.Equal(2, counts.Fans);
        Assert.Equal(2, counts.Sensors);
        Assert.Equal(0, counts.Other);
        Assert.Equal(4, counts.Modes);
    }

    [Fact]
    public void PackThermalInfo_Supports16BitSensorIdsAnd8BitFanIds()
    {
        Assert.Equal(0x00010104u, AwccOpcodes.PackThermalInfo(AwccOpcodes.InfoOpSensorTemp, 0x101u));
        Assert.Equal(0x00010604u, AwccOpcodes.PackThermalInfo(AwccOpcodes.InfoOpSensorTemp, 0x106u));
        Assert.Equal(0x00003205u, AwccOpcodes.PackThermalInfo(AwccOpcodes.InfoOpFanRpm, 0x32u));
        Assert.Equal(0x00003305u, AwccOpcodes.PackThermalInfo(AwccOpcodes.InfoOpFanRpm, 0x33u));
        Assert.Equal(0x0000000Bu, AwccOpcodes.PackThermalInfo(AwccOpcodes.InfoOpActiveThermalMode));
    }

    [Fact]
    public void PackThermalControl_PacksModeAndFanBoostCorrectly()
    {
        Assert.Equal(0x0000A001u, AwccOpcodes.PackThermalControlMode(AwccOpcodes.ModeBalanced));
        Assert.Equal(0x0000AB01u, AwccOpcodes.PackThermalControlMode(AwccOpcodes.ModeGMode));
        Assert.Equal(0x00553202u, AwccOpcodes.PackThermalControlBoost(0x32u, 85));
    }

    [Theory]
    [InlineData(0xFFFFFFFFu, true)]
    [InlineData(0xFFFFFFFEu, true)]
    [InlineData(0xFFFFFFF0u, true)]
    [InlineData(0xFFFFFFEFu, false)]
    [InlineData(0u, false)]
    [InlineData(2259u, false)]
    public void SentinelFiltering_BlocksErrorAndUnsupportedValues(uint raw, bool expectedSentinel)
    {
        Assert.Equal(expectedSentinel, AwccOpcodes.IsSentinel(raw));
        Assert.Equal(expectedSentinel ? null : raw, AwccOpcodes.Sanitize(raw));
    }

    [Theory]
    [InlineData(0u, 0, 100)]
    [InlineData(5u, 5, 95)]
    [InlineData(10u, 10, 90)]
    [InlineData(15u, 15, 85)]
    [InlineData(90u, 10, 90)]   // TjMax form readback
    [InlineData(85u, 15, 85)]   // TjMax form readback
    [InlineData(100u, 0, 100)]  // TjMax form readback
    public void NormalizeTccOffset_HandlesOffsetAndCeilingForms(uint raw, int expectedOffset, int expectedCeiling)
    {
        int? offset = AwccOpcodes.NormalizeTccOffset(AwccOpcodes.Sanitize(raw));
        Assert.Equal(expectedOffset, offset);
        Assert.Equal(expectedCeiling, AwccOpcodes.ComputeTccCeilingC(offset!.Value));
    }

    [Theory]
    [InlineData(0xFFFFFFFEu)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(50u)]
    [InlineData(120u)]
    public void NormalizeTccOffset_RejectsSentinelsAndOutOfRange(uint raw)
    {
        Assert.Null(AwccOpcodes.NormalizeTccOffset(AwccOpcodes.Sanitize(raw)));
    }

    [Fact]
    public void PackTccSet_ClampsAndPacksByte1()
    {
        Assert.Equal(0x00000A02u, AwccOpcodes.PackTccSet(10));
        Assert.Equal(0x00000F02u, AwccOpcodes.PackTccSet(25)); // clamped to 15
    }
}
