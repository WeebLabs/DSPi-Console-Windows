using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

public class WifiInputsTests
{
    private const WirelessSourceCaps Full = WirelessSourceCaps.Built | WirelessSourceCaps.AutoSwitch | WirelessSourceCaps.Input;
    private const byte On = WirelessSources.EnabledBit, Auto = WirelessSources.AutoSwitchBit;

    private static WirelessSourceRow Row(int index, byte settings, WirelessSourceLive live = 0, WirelessSourceCaps caps = Full) =>
        new(index, settings, settings, caps, live);

    private static WifiInputs Model(byte airPlay, byte vban, WirelessSourceLive live = 0, int source = 0,
        IReadOnlyDictionary<int, byte>? pending = null, string? name = "") =>
        new(new WirelessSources { Rows = new[] { Row(0, On), Row(1, airPlay, live), Row(2, vban) } },
            pending ?? new Dictionary<int, byte>(), source, name);

    [Fact]
    public void BluetoothIsLeftOutAndUnknownRowsAreNamed()
    {
        var m = new WifiInputs(new WirelessSources { Rows = new[] { Row(0, On), Row(1, 0, caps: WirelessSourceCaps.Built), Row(3, On) } },
            new Dictionary<int, byte>(), 0, null);
        Assert.Equal(new[] { "AirPlay", "VBAN", "Wireless source 3" }, m.Items.Select(i => i.Protocol.Name));
        Assert.Equal(new[] { "Not available on this device", "Not included in this firmware", null }, m.Items.Select(i => i.Unavailable));
        Assert.True(m.IsShown);
        Assert.False(new WifiInputs(null, new Dictionary<int, byte>(), 0, null).IsShown);
    }

    [Theory]
    [InlineData(0, 0, 0, null, null)]
    [InlineData(On, 0, 0, "Ready when selected", "Other devices can only find this input while it is the selected input.")]
    [InlineData(On | Auto, 0, 0, "Not available", "Other devices cannot reach this input on the network at the moment.")]
    [InlineData(On | Auto, 0x02, 0, "Ready for audio", null)]
    [InlineData(On, 0x01, 0, "Waiting for audio", "No audio has arrived yet. To turn this input off, choose another input source first.")]
    [InlineData(On, 0, 8, "Waiting for audio", "No audio has arrived yet. To turn this input off, choose another input source first.")]   // picked, not live yet
    [InlineData(On, 0x05, 8, "Playing audio", "To turn this input off, choose another input source first.")]
    [InlineData(On, 0x0D, 8, "Playing audio", "The DSPi switched to this input automatically. To turn this input off, choose another input source first.")]
    [InlineData(On, 0x12, 0, "Switching to this input", "Audio is waiting to play.")]
    public void StatusSaysWhatTheProtocolDoes(byte settings, byte live, int source, string? word, string? note)
    {
        var item = Model(settings, 0, (WirelessSourceLive)live, source).Items[0];
        Assert.Equal((word, note), (item.Status?.Word, item.Note));
    }

    [Fact]
    public void TheInputCannotBeTurnedOff()
    {
        var m = Model(On | Auto, On, source: 8);
        Assert.True(m.Items[0].Locked);
        Assert.Empty(m.Enable(1, false));
        Assert.Equal((2, (byte)0), Assert.Single(m.Enable(2, false)));
        Assert.Empty(m.Enable(2, true));
        Assert.Equal((2, On), Assert.Single(Model(0, 0).Enable(2, true)));
    }

    [Fact]
    public void AWriteCarriesOnlyWhatTheRowTakes()
    {
        var m = new WifiInputs(new WirelessSources { Rows = new[] { Row(1, 0x4E, caps: WirelessSourceCaps.Built | WirelessSourceCaps.Input) } },
            new Dictionary<int, byte>(), 0, null);
        Assert.Equal((1, On), Assert.Single(m.Enable(1, true)));
        Assert.False(m.HasAutoSwitch);
        Assert.Empty(m.SetAutoSwitch(true));
    }

    [Fact]
    public void OneAutoSwitchCoversThemAll()
    {
        Assert.Equal("Applies to AirPlay and VBAN.", Model(0, On).AutoSwitchScope);
        var mixed = Model(On | Auto, 0);
        Assert.False(mixed.AutoSwitchOn);
        Assert.Equal("Now on for AirPlay, and off for VBAN. Changing this sets all of them.", mixed.AutoSwitchScope);
        Assert.Equal((2, Auto), Assert.Single(mixed.SetAutoSwitch(true)));   // off rows follow too
        Assert.True(Model(On | Auto, Auto).AutoSwitchOn);
    }

    [Fact]
    public void AMissingStreamNameIsSaidWhileAutoSwitchWaitsForIt()
    {
        Assert.True(Model(0, On | Auto).Items[1].StreamNameMissing);
        Assert.False(Model(0, On | Auto, name: "Stream1").Items[1].StreamNameMissing);
        Assert.False(Model(0, On).Items[1].StreamNameMissing);
        Assert.False(Model(0, Auto).Items[1].ShowsStreamName);
        Assert.False(Model(On, 0).Items[0].ShowsStreamName);
    }

    [Fact]
    public void AWriteShowsUntilALaterReadHasSeenIt()
    {
        var writes = new PendingWrites<byte>();
        int before = writes.Clock;
        int first = writes.Begin(1, On);
        Assert.True(Model(0, 0, pending: writes.Values).Items[0].Enabled);
        writes.Reconcile(before);            // a read that was already out
        int during = writes.Clock;           // one that starts before the device answered
        writes.Finish(1, first, accepted: true);
        writes.Reconcile(during);
        Assert.Single(writes.Values);
        writes.Reconcile(writes.Clock);
        Assert.Empty(writes.Values);
    }

    [Fact]
    public async Task AQueuedWriteIsNotSentToTheNextDevice()
    {
        ulong? connection = 1;
        var queue = new DeviceWriteQueue();
        var sent = new List<string>();
        var firstAnswer = new TaskCompletionSource();
        Task Write(string name, Task? answer = null) => queue.RunAsync(() => connection, async current =>
        {
            if (current()) sent.Add(name);
            if (answer != null) await answer;
        });

        var first = Write("first", firstAnswer.Task);
        var second = Write("second");
        Assert.Equal(new[] { "first" }, sent);
        connection = 2;                      // another board while the second waits its turn
        firstAnswer.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(new[] { "first" }, sent);

        await Write("third");
        connection = null;
        await Write("made with no device");
        Assert.Equal(new[] { "first", "third" }, sent);
    }

    [Fact]
    public void ARefusalDropsOnlyItsOwnWrite()
    {
        var writes = new PendingWrites<byte>();
        int old = writes.Begin(1, On);
        int newer = writes.Begin(1, 0);
        writes.Begin(2, On);
        writes.Finish(1, old, accepted: false);
        Assert.Equal(0, writes.Values[1]);
        writes.Finish(1, newer, accepted: false);
        Assert.Equal(new[] { 2 }, writes.Values.Keys);
    }
}
