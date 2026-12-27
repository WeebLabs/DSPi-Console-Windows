using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>
/// The paged protocol of firmware 1.1.7 (P1 of docs/macos-1.1.7-parity-plan.md):
/// the probe and LAST_RESULT decoders (fed the bytes a real 1.1.7 board sent in
/// the P0 spike), the gate, the command set, and DspDevice's paged GET and SET.
/// </summary>
public class PagedProtocolTests
{
    private static byte[] Hex(string s) => s.Split('-', ' ').Select(b => Convert.ToByte(b, 16)).ToArray();

    // ── Decoders ──

    [Fact]
    public void ProbeReplyFromARealBoardDecodes()
    {
        var info = VendorProtocolInfo.TryParse(Hex("44-53-50-69-01-00-0E-00-40-00-00-01-00-00-00-00"))!.Value;
        Assert.Equal(1, info.Major);
        Assert.Equal(0, info.Minor);
        Assert.Equal(14, info.PageCount);
        Assert.Equal(64, info.MaxSetPayload);
        Assert.Equal(256, info.MaxGetReply);
        Assert.True(info.IsSupported);
    }

    [Fact]
    public void ProbeReplyWithoutTheMagicIsNotAProbeReply()
    {
        Assert.Null(VendorProtocolInfo.TryParse(Hex("01-01-17-08-01-07-03")));
        Assert.Null(VendorProtocolInfo.TryParse(Hex("44-53-50-68-01-00-0E-00-40-00-00-01-00-00-00-00")));
        Assert.Null(VendorProtocolInfo.TryParse(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void AnotherMajorIsNotSupported()
    {
        var info = VendorProtocolInfo.TryParse(Hex("44-53-50-69-02-00-0E-00-40-00-00-01-00-00-00-00"))!.Value;
        Assert.False(info.IsSupported);
    }

    [Fact]
    public void LastResultFromARealBoardDecodes()
    {
        // Page 0 refused as UNKNOWN; PROTOCOL_INFO with wValue 5 refused as ADDRESS.
        var page0 = VendorLastResult.TryParse(Hex("10-00-01-10-00-00-00-00"))!.Value;
        Assert.Equal(new VendorLastResult(0x0010, true, 0x10, 0), page0);
        var address = VendorLastResult.TryParse(Hex("10-01-01-13-05-00-00-00"))!.Value;
        Assert.Equal(new VendorLastResult(0x0110, true, 0x13, 5), address);
        Assert.True(address.Matches(0x0110, isGet: true, wValue: 5));
        Assert.False(address.Matches(0x0110, isGet: false, wValue: 5));
        Assert.False(address.Matches(0x0110, isGet: true, wValue: 0));
    }

    // ── Gate ──

    [Theory]
    // Unknown: nothing until the probe answers.
    [InlineData(VendorProtocolState.Unknown, true, 0x10, 0x0102, LinkStatus.NoDevice)]
    [InlineData(VendorProtocolState.Unknown, true, 0x7F, 0x0002, LinkStatus.NoDevice)]
    // Legacy: only the old GET_PLATFORM and ENTER_BOOTLOADER, as INs on page 0.
    [InlineData(VendorProtocolState.Legacy, true, 0x7F, 0x0002, null)]
    [InlineData(VendorProtocolState.Legacy, true, 0xF0, 0x0002, null)]
    [InlineData(VendorProtocolState.Legacy, false, 0xF0, 0x0002, LinkStatus.Unsupported)]
    [InlineData(VendorProtocolState.Legacy, true, 0x7F, 0x0102, LinkStatus.Unsupported)]
    // ROUTE.MASTER_VOLUME_SAVED GET: 1.1.6 would run FACTORY_RESET (0x53).
    [InlineData(VendorProtocolState.Legacy, true, 0x53, 0x0502, LinkStatus.Unsupported)]
    [InlineData(VendorProtocolState.Legacy, true, 0x50, 0x0002, LinkStatus.Unsupported)]
    // Unsupported: nothing.
    [InlineData(VendorProtocolState.Unsupported, true, 0x10, 0x0102, LinkStatus.Unsupported)]
    // Paged: anything with a page; page 0 refused locally as the board would.
    [InlineData(VendorProtocolState.Paged, true, 0x10, 0x0102, null)]
    [InlineData(VendorProtocolState.Paged, false, 0x21, 0x0502, null)]
    [InlineData(VendorProtocolState.Paged, true, 0x7F, 0x0002, LinkStatus.VcUnknown)]
    [InlineData(VendorProtocolState.Paged, false, 0x44, 0x0002, LinkStatus.VcUnknown)]
    public void GateLetsThroughOnlyWhatTheBoardCanSafelyTake(VendorProtocolState state, bool isGet, byte request, ushort wIndex, LinkStatus? expected)
    {
        Assert.Equal(expected, VendorGate.Refusal(state, isGet, request, wIndex));
    }

    [Fact]
    public void AStallTakesTheBoardsReasonOnlyWhenTheRecordNamesTheRequest()
    {
        var record = new VendorLastResult(0x0521, IsGet: true, Code: 0x13, WValue: 9);
        Assert.Equal(LinkStatus.VcAddress, VendorGate.Explain(record, 0x21, 0x0502, isGet: true, wValue: 9));
        // Another program's request, another direction, another address, no record, or OK.
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record, 0x22, 0x0502, isGet: true, wValue: 9));
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record, 0x21, 0x0502, isGet: false, wValue: 9));
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record, 0x21, 0x0502, isGet: true, wValue: 8));
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(null, 0x21, 0x0502, isGet: true, wValue: 9));
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record with { Code = 0 }, 0x21, 0x0502, isGet: true, wValue: 9));
        // A code this build doesn't know never aliases a Link status or goes out undefined.
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record with { Code = 0x01 }, 0x21, 0x0502, isGet: true, wValue: 9));
        Assert.Equal(LinkStatus.Error, VendorGate.Explain(record with { Code = 0x1B }, 0x21, 0x0502, isGet: true, wValue: 9));
        // The interface byte of wIndex is not part of the command ID.
        Assert.Equal(LinkStatus.VcAddress, VendorGate.Explain(record, 0x21, 0x0500, isGet: true, wValue: 9));
    }

    [Fact]
    public void EveryResultCodeIsAKnownStatus()
    {
        for (byte code = 0x10; code <= 0x1A; code++)
        {
            Assert.True(LinkStatusExtensions.IsDefined(code));
            Assert.True(((LinkStatus)code).IsDeviceRefusal());
        }
        Assert.True(LinkStatus.VcBusy.IsRetryable());
        Assert.False(LinkStatus.VcState.IsRetryable());
        Assert.False(LinkStatus.Timeout.IsRetryable());
        Assert.False(LinkStatus.Error.IsDeviceRefusal());
    }

    // ── Command set ──

    [Fact]
    public void PageListFromARealBoardDecodes()
    {
        var pages = VendorCommandSet.ParsePageList(Hex("01-02-02-01-03-02-04-01-05-01-06-01-07-01-08-03-09-01-0A-01-0B-01-0C-01-0D-01-F0-01"));
        Assert.Equal(14, pages.Count);
        Assert.Equal(((byte)0x01, (byte)2), pages[0]);
        Assert.Equal(((byte)0x08, (byte)3), pages[7]);
        Assert.Equal(((byte)0xF0, (byte)1), pages[^1]);
    }

    [Fact]
    public void BitmapsSayWhichDirectionsExist()
    {
        var bitmap = new byte[64];
        // SYS.PROTOCOL_INFO (0x10): GET only. SYS.DEVICE_NAME (0x24): GET and SET. SYS.ENTER_BOOTLOADER (0x30): SET only.
        bitmap[0x10 >> 3] |= 1 << (0x10 & 7);
        bitmap[0x24 >> 3] |= 1 << (0x24 & 7);
        bitmap[32 + (0x24 >> 3)] |= 1 << (0x24 & 7);
        bitmap[32 + (0x30 >> 3)] |= 1 << (0x30 & 7);
        var set = VendorCommandSet.From([(0x01, 2, bitmap), (0x02, 1, new byte[10])]);

        Assert.True(set.Implements(VC.SYS.PROTOCOL_INFO, get: true));
        Assert.False(set.Implements(VC.SYS.PROTOCOL_INFO, get: false));
        Assert.True(set.Implements(VC.SYS.DEVICE_NAME, get: true));
        Assert.True(set.Implements(VC.SYS.DEVICE_NAME, get: false));
        Assert.False(set.Implements(VC.SYS.ENTER_BOOTLOADER, get: true));
        Assert.True(set.Implements(VC.SYS.ENTER_BOOTLOADER));
        Assert.False(set.Implements(VC.SYS.PAGE_LIST));
        // An unlisted page has nothing.
        Assert.False(set.HasPage(0x05));
        Assert.False(set.Implements(VC.ROUTE.OUTPUT_GAIN));
        // A page whose bitmap failed to read stays listed, its commands
        // unknown, and falls back to the registry rather than going dark.
        Assert.True(set.HasPage(0x02));
        Assert.Equal([(byte)0x02], set.UnreadPages);
        Assert.Null(set.Lookup(VC.STORE.PRESET_SAVE, get: false));
        Assert.True(set.Implements(VC.STORE.PRESET_SAVE, get: false));
        Assert.False(set.Implements(VC.STORE.PRESET_SAVE, get: true));
        Assert.Equal(2, set.PageRevision(0x01));
    }

    // ── DspDevice's paged GET and SET ──

    private sealed class PagedFake : IDspTransport
    {
        public VendorProtocolState Protocol { get; set; } = VendorProtocolState.Paged;
        public ushort Session => 1;
        public ulong Generation { get; set; } = 1;
        public bool IsConnected { get; set; } = true;
        public string? ErrorMessage => null;
        public DSPiDeviceInfo? SelectedDevice => null;
        public IReadOnlyList<DSPiDeviceInfo> AvailableDevices => Array.Empty<DSPiDeviceInfo>();
#pragma warning disable CS0067
        public event EventHandler<DSPiDeviceInfo>? Connected;
        public event EventHandler? Disconnected;
        public event EventHandler? AvailableDevicesChanged;
        public event EventHandler? ErrorMessageChanged;
        public event EventHandler? SelectedDeviceChanged;
        public event EventHandler<LinkNotification>? NotificationReceived;
#pragma warning restore CS0067

        public readonly List<(bool IsGet, byte Request, ushort Value, ushort Index, int Length)> Sent = new();
        public Func<bool, byte, ushort, ushort, (LinkStatus, byte[])> Answer = (_, _, _, _) => (LinkStatus.Ok, new byte[4]);

        public void RaiseConnected() => Connected?.Invoke(this, new DSPiDeviceInfo("SERIAL", "path"));

        public LinkStatus ControlIn(byte request, ushort value, ushort index, int length, out byte[] data)
        {
            Sent.Add((true, request, value, index, length));
            (var status, data) = Answer(true, request, value, index);
            return status;
        }

        public LinkStatus ControlOut(byte request, ushort value, ushort index, ReadOnlySpan<byte> data)
        {
            Sent.Add((false, request, value, index, data.Length));
            return Answer(false, request, value, index).Item1;
        }

        /// <summary>The SETs sent through the waiting path, by command id.</summary>
        public readonly List<ushort> Waited = new();

        public LinkStatus ControlOutAndWait(byte request, ushort value, ushort index, ReadOnlySpan<byte> data)
        {
            Waited.Add((ushort)((index & 0xFF00) | request));
            return ControlOut(request, value, index, data);
        }

        public void Start() { }
        public void Stop() { }
        public void SelectDevice(DSPiDeviceInfo device) { }
        public void Reconnect() { }
        public void Disconnect() { }
        public T Exclusive<T>(Func<T> body) => body();
        public byte[]? ReadBulkParams() => null;
        public void MarkDisconnected() { }
        public void Dispose() { }
    }

    private static (DspDevice Device, PagedFake Fake) Make(VendorProtocolState state = VendorProtocolState.Paged)
    {
        var fake = new PagedFake { Protocol = state };
        var device = new DspDevice(fake)
        {
            RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero },
            TimeoutRetryDelay = TimeSpan.Zero,
            BandRetryDelay = TimeSpan.Zero,
            BandBusyBackoff = TimeSpan.Zero,
        };
        return (device, fake);
    }

    [Fact]
    public void AGetCarriesThePageInWIndex()
    {
        var (device, fake) = Make();
        Assert.Equal(LinkStatus.Ok, device.Get(VC.ROUTE.OUTPUT_GAIN, 1, 4, out _));
        Assert.Equal((true, (byte)0x21, (ushort)1, (ushort)0x0502, 4), fake.Sent.Single());
    }

    [Fact]
    public void ASetCarriesThePageInWIndex()
    {
        var (device, fake) = Make();
        Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 1, BitConverter.GetBytes(-6.0f)));
        Assert.Equal((false, (byte)0x21, (ushort)1, (ushort)0x0502, 4), fake.Sent.Single());
    }

    /// <summary>A setter that reports the board's refusal must have the board's
    /// answer: over DSPi Link an ordinary SET is not waited for, so these take
    /// the waiting path (the Mac's setAndWait), and the refusal comes back.</summary>
    [Fact]
    public void ASetterThatReportsARefusalWaitsForTheBoard()
    {
        var (device, fake) = Make();
        fake.Answer = (get, _, _, _) => (get ? LinkStatus.Ok : LinkStatus.VcState, new byte[4]);
        Assert.NotEqual(PinConfigResult.Success, device.SetMckPin(15));
        Assert.Contains(VC.CLOCK.MCK_PIN.Id, fake.Waited);
        Assert.NotEqual(LinkStatus.Ok, device.SetInputSource(InputSource.Spdif));
        Assert.Contains(VC.INPUT.SOURCE.Id, fake.Waited);
    }

    [Fact]
    public void AnOrdinarySetIsNotWaitedFor()
    {
        var (device, fake) = Make();
        device.Set(VC.ROUTE.OUTPUT_GAIN, 1, BitConverter.GetBytes(-6.0f));
        Assert.Empty(fake.Waited);
    }

    [Theory]
    [InlineData(VendorProtocolState.Unknown, LinkStatus.NoDevice)]
    [InlineData(VendorProtocolState.Legacy, LinkStatus.Unsupported)]
    [InlineData(VendorProtocolState.Unsupported, LinkStatus.Unsupported)]
    public void NothingPagedReachesABoardThatIsNotPaged(VendorProtocolState state, LinkStatus expected)
    {
        var (device, fake) = Make(state);
        Assert.Equal(expected, device.Get(VC.SYS.PLATFORM, 0, 7, out _));
        Assert.Equal(expected, device.Set(VC.STORE.RESET_SOUND));
        Assert.Null(device.GetBytes(VC.SYS.PLATFORM));
        Assert.False(device.LoadCommands());
        Assert.Empty(fake.Sent);
    }

    [Fact]
    public void WrongDirectionsAndLengthsAreRefusedBeforeSending()
    {
        var (device, fake) = Make();
        Assert.Equal(LinkStatus.VcDirection, device.Set(VC.SYS.PROTOCOL_INFO));               // GET only
        Assert.Equal(LinkStatus.VcDirection, device.Get(VC.SYS.ENTER_BOOTLOADER, 0, 1, out _)); // SET only
        Assert.Equal(LinkStatus.VcLength, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[2]));
        Assert.Equal(LinkStatus.VcLength, device.Set(VC.FILTER.BAND, 0, new byte[15]));
        Assert.Equal(LinkStatus.VcUnknown, device.Get(new VendorCommand(0x0010), 0, 4, out _));
        Assert.Empty(fake.Sent);
    }

    [Theory]
    [InlineData(LinkStatus.VcBusy)]
    [InlineData(LinkStatus.Busy)]
    [InlineData(LinkStatus.BulkLocked)]
    [InlineData(LinkStatus.CrcError)]
    [InlineData(LinkStatus.RateLimited)]
    public void ARetryableStatusIsResentThreeTimesThenReported(LinkStatus retryable)
    {
        var (device, fake) = Make();
        int busy = 2;
        fake.Answer = (_, _, _, _) => (busy-- > 0 ? retryable : LinkStatus.Ok, Array.Empty<byte>());
        Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
        Assert.Equal(3, fake.Sent.Count);

        fake.Sent.Clear();
        fake.Answer = (_, _, _, _) => (retryable, Array.Empty<byte>());
        Assert.Equal(retryable, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
        Assert.Equal(4, fake.Sent.Count);   // the first try and three retries

        fake.Sent.Clear();
        Assert.Equal(retryable, device.Get(VC.ROUTE.OUTPUT_GAIN, 0, 4, out _));
        Assert.Equal(4, fake.Sent.Count);
    }

    [Fact]
    public void AResendNeverOvertakesANewerWriteToTheSameControl()
    {
        var (device, fake) = Make();
        bool first = true;
        fake.Answer = (_, _, value, _) =>
        {
            if (!first) return (LinkStatus.Ok, Array.Empty<byte>());
            first = false;
            // A newer write to the same command and address goes out while the
            // first waits to be resent, and another to a different address.
            Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
            Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 1, new byte[4]));
            return (LinkStatus.VcBusy, Array.Empty<byte>());
        };
        // The older write gives way: the newer one carries the intent.
        Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
        Assert.Equal(3, fake.Sent.Count);
    }

    [Fact]
    public void ABandStillBusyAfterItsBudgetIsTriedOnceMoreThenReported()
    {
        var (device, fake) = Make();
        device.BandBusyBudget = TimeSpan.Zero;
        fake.Answer = (_, _, _, _) => (LinkStatus.VcBusy, Array.Empty<byte>());
        Assert.Equal(LinkStatus.VcBusy, device.Set(VC.FILTER.BAND, 0, new byte[16]));
        Assert.Equal(2, fake.Sent.Count);   // one window, the backoff, one more window

        fake.Sent.Clear();
        device.BandBusyBudget = TimeSpan.FromSeconds(5);
        int busy = 20;
        fake.Answer = (_, _, _, _) => (busy-- > 0 ? LinkStatus.VcBusy : LinkStatus.Ok, Array.Empty<byte>());
        Assert.Equal(LinkStatus.Ok, device.Set(VC.FILTER.BAND_BYPASS, 0x0102, new byte[] { 1 }));
        Assert.Equal(21, fake.Sent.Count);  // resent for as long as the budget allows
    }

    [Fact]
    public void OnlyReadsAreRetriedAfterATimeoutAndOnlyOnce()
    {
        var (device, fake) = Make();
        int timeouts = 1;
        fake.Answer = (_, _, _, _) => (timeouts-- > 0 ? LinkStatus.Timeout : LinkStatus.Ok, new byte[4]);
        Assert.Equal(LinkStatus.Ok, device.Get(VC.ROUTE.OUTPUT_GAIN, 0, 4, out _));
        Assert.Equal(2, fake.Sent.Count);

        fake.Sent.Clear();
        fake.Answer = (_, _, _, _) => (LinkStatus.Timeout, new byte[4]);
        Assert.Equal(LinkStatus.Timeout, device.Get(VC.ROUTE.OUTPUT_GAIN, 0, 4, out _));
        Assert.Equal(2, fake.Sent.Count);   // spec 8.1: once

        // A write that timed out may have run: report it, don't send it again.
        fake.Sent.Clear();
        fake.Answer = (_, _, _, _) => (LinkStatus.Timeout, Array.Empty<byte>());
        Assert.Equal(LinkStatus.Timeout, device.Set(VC.STORE.PRESET_SAVE, 0));
        Assert.Single(fake.Sent);
    }

    [Fact]
    public void AWriteWhoseStatusIsThrownAwayReportsItsRefusal()
    {
        var (device, fake) = Make();
        var seen = new List<VendorRefusal>();
        void Seen(VendorRefusal r) { if (r.Command == VC.ROUTE.MASTER_VOLUME) lock (seen) seen.Add(r); }
        DeviceRefusal.Refused += Seen;
        try
        {
            fake.Answer = (_, _, _, _) => (LinkStatus.VcValue, Array.Empty<byte>());
            Assert.False(device.SetMasterVolume(-6f));
            var refusal = Assert.Single(seen);
            Assert.Equal(LinkStatus.VcValue, refusal.Status);
            Assert.Equal("Device refused a change: value out of range", refusal.Message);
            Assert.Equal("ROUTE.MASTER_VOLUME (wValue 0): value out of range", refusal.Detail);

            // A lost link and another console's lock have their own indicators.
            seen.Clear();
            fake.Answer = (_, _, _, _) => (LinkStatus.Locked, Array.Empty<byte>());
            Assert.False(device.SetMasterVolume(-6f));
            fake.Answer = (_, _, _, _) => (LinkStatus.NoDevice, Array.Empty<byte>());
            Assert.False(device.SetMasterVolume(-6f));
            Assert.Empty(seen);
        }
        finally { DeviceRefusal.Refused -= Seen; }
    }

    [Theory]
    [InlineData(LinkStatus.VcPinInvalid, "that pin cannot be used for this")]
    [InlineData(LinkStatus.VcBlocked, "available over USB only")]
    [InlineData(LinkStatus.VcBusy, "the device stayed busy")]
    [InlineData(LinkStatus.Timeout, "no answer in time; it may not have been applied")]
    [InlineData(LinkStatus.Denied, "this Console does not have permission to change it")]
    [InlineData((LinkStatus)0x30, "unknown reason (code 0x30)")]
    public void ARefusalIsWordedForTheUser(LinkStatus status, string reason)
    {
        var refusal = new VendorRefusal(VC.FILTER.BAND, 0x0102, status);
        Assert.True(refusal.IsReportable);
        Assert.Equal(reason, refusal.Reason);
    }

    [Theory]
    [InlineData(LinkStatus.VcPinInvalid, (byte)1)]
    [InlineData(LinkStatus.VcPinInUse, (byte)2)]
    [InlineData(LinkStatus.VcValue, (byte)5)]
    [InlineData(LinkStatus.Timeout, (byte)0xFF)]
    public void ARefusedControlInterfaceConfigIsWordedAsItsPinStatusAndNotReadBack(LinkStatus status, byte expected)
    {
        var (device, fake) = Make();
        fake.Answer = (get, _, _, _) => (get ? LinkStatus.Ok : status, new byte[8]);
        Assert.Equal(expected, device.SetUartCtrlConfig(new UartCtrlConfig()));
        // 1.1.7 leaves XPORT.STATUS alone on a refusal: reading it would report the last apply.
        Assert.DoesNotContain(fake.Sent, x => x.IsGet);
    }

    [Fact]
    public void ARefusalIsReportedAsTheBoardsReason()
    {
        var (device, fake) = Make();
        fake.Answer = (_, _, _, _) => (LinkStatus.VcValue, Array.Empty<byte>());
        Assert.Equal(LinkStatus.VcValue, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
        Assert.Single(fake.Sent);
    }

    /// <summary>A board's page list and bitmaps: SYS with only PROTOCOL_INFO,
    /// PAGE_LIST and PAGE_COMMANDS (GET), and ROUTE with OUTPUT_GAIN both ways.</summary>
    private static (LinkStatus, byte[]) Board(bool isGet, byte request, ushort value, ushort index)
    {
        if (!isGet) return (LinkStatus.Ok, Array.Empty<byte>());
        if (index == VC.SYS.PAGE_LIST.WIndex(2) && request == VC.SYS.PAGE_LIST.Number)
            return (LinkStatus.Ok, Hex("01-02-05-01"));
        if (index == VC.SYS.PAGE_COMMANDS.WIndex(2) && request == VC.SYS.PAGE_COMMANDS.Number)
        {
            var bitmap = new byte[64];
            void Bit(int n, bool set) => bitmap[(set ? 32 : 0) + (n >> 3)] |= (byte)(1 << (n & 7));
            if (value == 0x01) { Bit(0x10, false); Bit(0x11, false); Bit(0x12, false); }
            if (value == 0x05) { Bit(0x21, false); Bit(0x21, true); }
            return (LinkStatus.Ok, bitmap);
        }
        return (LinkStatus.Ok, new byte[4]);
    }

    [Fact]
    public void CommandsTheBoardLacksAreRefusedLocallyOnceItsListIsRead()
    {
        var (device, fake) = Make();
        fake.Answer = Board;
        Assert.True(device.LoadCommands());
        Assert.Equal(3, fake.Sent.Count);   // the page list, then one bitmap per page

        fake.Sent.Clear();
        Assert.True(device.Implements(VC.ROUTE.OUTPUT_GAIN, get: false));
        Assert.False(device.Implements(VC.FX.UPMIX_CONFIG, get: true));
        Assert.Equal(LinkStatus.VcUnknown, device.Get(VC.FX.UPMIX_CONFIG, 0, 44, out _));
        Assert.Equal(LinkStatus.VcUnknown, device.Get(VC.SYS.PLATFORM, 0, 7, out _));
        Assert.Empty(fake.Sent);
        Assert.Equal(LinkStatus.Ok, device.Set(VC.ROUTE.OUTPUT_GAIN, 0, new byte[4]));
        Assert.Single(fake.Sent);
    }

    [Fact]
    public void TheCommandListIsReadAtConnectAndDroppedWithTheBoard()
    {
        var (device, fake) = Make();
        fake.Answer = Board;
        fake.RaiseConnected();
        Assert.NotNull(device.Commands);
        Assert.True(device.Commands!.HasPage(0x05));

        fake.Generation++;   // another board
        Assert.Null(device.Commands);
        Assert.True(device.Implements(VC.FX.UPMIX_CONFIG, get: true));   // the registry's answer meanwhile
    }

    [Fact]
    public void ALegacyBoardsConnectReadsNoCommandList()
    {
        var (device, fake) = Make(VendorProtocolState.Legacy);
        fake.RaiseConnected();
        Assert.Null(device.Commands);
        Assert.Empty(fake.Sent);
    }

    [Fact]
    public void GetBytesAsksForTheRegistryLength()
    {
        var (device, fake) = Make();
        fake.Answer = (_, _, _, _) => (LinkStatus.Ok, new byte[7]);
        Assert.Equal(7, device.GetBytes(VC.SYS.PLATFORM)!.Length);
        Assert.Equal(7, fake.Sent.Single().Length);
        fake.Sent.Clear();
        device.GetBytes(VC.SYS.PIN_CLAIMS);   // variable length: the protocol's largest reply
        Assert.Equal(256, fake.Sent.Single().Length);
    }

    // ── The hub's identity read ──

    [Fact]
    public void TheHubReadsAPagedBoardsIdentityThroughSysCommands()
    {
        var fake = new PagedFake();
        var name = new byte[32];
        "Weeb's DSPi"u8.CopyTo(name);
        fake.Answer = (_, request, _, index) =>
            index == VC.SYS.PLATFORM.WIndex(2) && request == VC.SYS.PLATFORM.Number ? (LinkStatus.Ok, Hex("01-01-17-08-01-07-03"))
            : index == VC.SYS.DEVICE_NAME.WIndex(2) && request == VC.SYS.DEVICE_NAME.Number ? (LinkStatus.Ok, name)
            : (LinkStatus.VcUnknown, Array.Empty<byte>());
        var info = UsbHubDevice.ReadInfo(fake, "SERIAL")!;
        Assert.Equal("1.1.7", info.Firmware);
        Assert.Equal(3, info.FirmwareBeta);
        Assert.Equal(8, info.Outputs);
        Assert.Equal("Weeb's DSPi", info.BoardName);
        Assert.All(fake.Sent, s => Assert.NotEqual(0, s.Index >> 8));
    }

    [Fact]
    public void TheHubReadsOnlyALegacyBoardsPlatform()
    {
        var fake = new PagedFake { Protocol = VendorProtocolState.Legacy };
        fake.Answer = (_, request, _, index) =>
            request == 0x7F && index == 2 ? (LinkStatus.Ok, Hex("01-01-16-08-01-06-00")) : (LinkStatus.Unsupported, Array.Empty<byte>());
        var info = UsbHubDevice.ReadInfo(fake, "SERIAL")!;
        Assert.Equal("1.1.6", info.Firmware);
        Assert.Null(info.BoardName);
        Assert.Equal((true, (byte)0x7F, (ushort)0, (ushort)2, 7), fake.Sent.Single());
    }
}
