using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>The names the firmware gives a channel nobody named
/// (get_default_channel_name in usb_audio.c).</summary>
public class ChannelDefaultNamesTests
{
    [Theory]
    [InlineData(0, 0, "USB 1")]
    [InlineData(7, 0, "USB 8")]
    [InlineData(1, 1, "SPDIF R")]
    [InlineData(2, 2, "I2S 2 L")]
    [InlineData(4, 3, "ADAT 5")]
    [InlineData(0, 4, "SPDIF 2 L")]
    [InlineData(1, 6, "SPDIF 4 R")]
    [InlineData(0, 7, "BT L")]
    [InlineData(1, 8, "AirPlay R")]
    [InlineData(0, 9, "VBAN L")]
    public void AnInputIsNamedForItsSource(int index, byte source, string name)
    {
        Assert.Equal(name, ChannelDefaultNames.Input(index, source));
        Assert.True(ChannelDefaultNames.IsInputDefault(index, name));
    }

    [Theory]
    [InlineData(0, 0, "SPDIF 1 L")]
    [InlineData(3, 1, "I2S 2 R")]
    [InlineData(6, 2, "PWM 4 L")]
    public void AnOutputIsNamedForItsType(int index, byte type, string name)
    {
        Assert.Equal(name, ChannelDefaultNames.Output(index, type));
        Assert.True(ChannelDefaultNames.IsOutputDefault(index, name));
    }

    [Fact]
    public void AnotherChannelsDefaultIsANameOfItsOwn()
    {
        Assert.False(ChannelDefaultNames.IsInputDefault(0, "USB 2"));
        Assert.False(ChannelDefaultNames.IsOutputDefault(0, "SPDIF 1 R"));
        Assert.False(ChannelDefaultNames.IsOutputDefault(0, "Tweeter"));
    }
}
