using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

/// <summary>How the device's saving is read and put into words (firmware 1.1.7).</summary>
public class DeviceSavingTests
{
    private static DeviceSaveState State(SaveFlags flags, byte seconds = 0) => new(flags, seconds, 0);

    [Fact]
    public void TheReplyAndTheNotificationHaveSecondsAndResultInOppositeOrder()
    {
        var reply = new byte[] { 0x03, 0x06, 5, 9, 1, 2, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0 };
        var read = DeviceSaveState.FromReply(reply)!.Value;
        Assert.Equal(SaveFlags.SoundChanged | SaveFlags.DevicePending | SaveFlags.SoundAutomatic | SaveFlags.PresetWiring, read.Flags);
        Assert.Equal((9, 5, 0x201u), (read.Seconds, read.LastResult, read.Saves));
        Assert.True(read.PresetListPending);
        Assert.Null(DeviceSaveState.FromReply(reply.AsSpan(0, 15)));

        var told = DeviceSaveState.FromNotification(new byte[] { 1, 0x18, 0, 7, 0x0C, 0, 0xFF, 4 })!.Value;
        Assert.Equal(SaveFlags.ValuePending | SaveFlags.WaitsForSilence, told.Flags);
        Assert.Equal((DeviceSaveState.AtSilence, 4), (told.Seconds, told.LastResult));
    }

    [Theory]
    [InlineData(SaveFlags.WriteFailed | SaveFlags.Held | SaveFlags.DevicePending, 3, "The last save did not work", true)]
    [InlineData(SaveFlags.Held | SaveFlags.DevicePending, 0xFF, "Applying changes", false)]
    [InlineData(SaveFlags.ValuePending, 0xFF, "Volume saves when the audio stops", true)]
    [InlineData(SaveFlags.ValuePending | SaveFlags.DevicePending, 0xFF, "Saves when the audio stops", true)]
    [InlineData(SaveFlags.DevicePending, 4, "Saving in 4 s", true)]
    [InlineData(SaveFlags.DevicePending, 0, "Saving", true)]
    [InlineData(SaveFlags.SoundChanged, 0, "Device settings saved", false)]
    public void TheMostImportantStatusIsShown(SaveFlags flags, byte seconds, string title, bool canSave)
    {
        var status = SaveStatus.From(State(flags, seconds));
        Assert.Equal(title, status.Title);
        Assert.Equal(canSave, status.CanSaveNow);
    }

    [Fact]
    public void TheTwoStartupModesAndThePolicyRoundTrip()
    {
        Assert.Equal(new byte[] { 1, 0, 0, 0xA0, 0xC1 }, new StartupVolume(true, -20f).ToBytes());
        Assert.Equal(new StartupVolume(false, -20f), StartupVolume.FromReply(new byte[] { 0, 0, 0, 0xA0, 0xC1 }));
        Assert.Equal(new byte[] { 1, 60 }, new SavePolicy(true, 99).ToBytes());
        Assert.Equal(new SavePolicy(false, 7), SavePolicy.FromReply(new byte[] { 0, 7 }));
    }

    [Fact]
    public void UndoIsOfferedOnlyForARealSlot()
    {
        Assert.Equal("Undo Save of Preset 3…", PresetUndo.FromReply(new byte[] { 1, 2 })!.Value.Title);
        Assert.Equal("Undo Clear of Preset 10…", PresetUndo.FromReply(new byte[] { 2, 9 })!.Value.Title);
        Assert.Null(PresetUndo.FromReply(new byte[] { 0, 0 }));
        Assert.Null(PresetUndo.FromReply(new byte[] { 1, 10 }));
    }

    [Theory]
    [InlineData(0b10, 0, "Limiter of Out 1")]
    [InlineData(0b111, 0, "Limiters of Out 0, Out 1 and Out 2")]
    [InlineData(0b1111, 3, "4 limiters, output latency and LG Sound Sync")]
    [InlineData(0, 4, "Automatic Runs")]
    public void TemporarySettingsAreNamed(int limiters, byte others, string subject)
    {
        var changes = TemporaryChanges.FromReply(new byte[] { (byte)limiters, 0, others, 1 })!.Value;
        Assert.Equal(subject, changes.Subject(o => $"Out {o}"));
        Assert.Equal("an automation", changes.Origin);
        Assert.False(changes.IsEmpty);
    }
}
