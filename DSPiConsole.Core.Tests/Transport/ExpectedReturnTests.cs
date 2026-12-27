using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Wifi;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>The board waited for after a restart, an install or a sleep, and
/// the choice of a known Wi-Fi board when nothing is attached.</summary>
public class ExpectedReturnTests
{
    private DateTime _now = new(2026, 1, 1);
    private bool _installing;
    private readonly ExpectedReturn _expected;
    private static readonly DSPiDeviceInfo A = new("AAAA", "usb-a");
    private static readonly DSPiDeviceInfo B = new("BBBB", "usb-b");

    public ExpectedReturnTests() => _expected = new ExpectedReturn(() => _now, () => _installing);

    private void Pass(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    [Fact]
    public void ADropNobodyCausedOpensTheNextBoardAtOnce()
    {
        _expected.Scanned(open: null, dropped: "AAAA");
        Assert.Null(_expected.Awaited);
        Assert.Equal(B, _expected.Choose(new[] { B }, "AAAA"));
        Assert.Equal(A, _expected.Choose(new[] { B, A }, "AAAA"));
        Assert.Null(_expected.Choose(Array.Empty<DSPiDeviceInfo>(), "AAAA"));
    }

    [Fact]
    public void ARestartedBoardIsWaitedForUntilItReturns()
    {
        int changes = 0;
        _expected.AwaitedChanged += (_, _) => changes++;
        _expected.Expect("AAAA");
        _expected.Scanned(open: "AAAA", dropped: null);   // not gone yet
        Assert.Null(_expected.Awaited);
        _expected.Scanned(open: null, dropped: "AAAA");
        Assert.Equal("AAAA", _expected.Awaited);
        Assert.Null(_expected.Choose(new[] { B }, "AAAA"));
        Assert.Equal(A, _expected.Choose(new[] { B, A }, "BBBB"));
        _expected.Scanned(open: "AAAA", dropped: null);
        Assert.Null(_expected.Awaited);
        Assert.Equal(2, changes);
        // Back: a later drop is an ordinary one.
        _expected.Scanned(open: null, dropped: "AAAA");
        Assert.Null(_expected.Awaited);
    }

    [Fact]
    public void TheWaitEndsAfter15SecondsOrOnAPick()
    {
        _expected.Expect("AAAA");
        _expected.Scanned(open: null, dropped: "AAAA");
        Pass(14);
        _expected.Scanned(open: null, dropped: null);
        Assert.Equal("AAAA", _expected.Awaited);
        Pass(1);
        _expected.Scanned(open: null, dropped: null);
        Assert.Null(_expected.Awaited);

        _expected.Expect("AAAA");
        _expected.Scanned(open: null, dropped: "AAAA");
        _expected.End();
        Assert.Null(_expected.Awaited);
    }

    [Fact]
    public void AnInstallExpectsItsBoardAndExtendsTheWait()
    {
        _installing = true;
        _expected.Scanned(open: null, dropped: "AAAA");   // put into BOOTSEL by hand
        Assert.Equal("AAAA", _expected.Awaited);
        Pass(60);
        _expected.Scanned(open: null, dropped: null);
        Assert.Equal("AAAA", _expected.Awaited);
        _installing = false;
        _expected.Scanned(open: null, dropped: null);
        Assert.Null(_expected.Awaited);
    }

    [Fact]
    public void ASleepIsWaitedOutAndTheWindowStartsOnWake()
    {
        _expected.ExpectThroughSleep("AAAA");
        Pass(3600);
        _expected.Scanned(open: null, dropped: "AAAA");
        Assert.Equal("AAAA", _expected.Awaited);
        _expected.Woke("BBBB");   // the one in use at sleep, not what is selected now
        Pass(14);
        _expected.Scanned(open: null, dropped: null);
        Assert.Equal("AAAA", _expected.Awaited);
        Pass(1);
        _expected.Scanned(open: null, dropped: null);
        Assert.Null(_expected.Awaited);
    }

    // ── The automatic Wi-Fi choice ──

    private static WifiReachableDevice Wifi(string serial, bool open = false) => new(serial, null, null, open, "192.0.2.10", 5005);

    [Fact]
    public void TheLastAttachedBoardComesFirstThenAdoptedOnesBySerial()
    {
        var auto = new WifiAutoConnect { LastAttached = "CCCC" };
        Assert.Equal("CCCC", auto.Choose(new[] { Wifi("BBBB"), Wifi("CCCC"), Wifi("AAAA") }, _now));
        Assert.Equal("AAAA", auto.Choose(new[] { Wifi("BBBB"), Wifi("AAAA") }, _now));
        // A stranger's open board never; one's own last one, yes.
        Assert.Null(auto.Choose(new[] { Wifi("DDDD", open: true) }, _now));
        Assert.Equal("CCCC", auto.Choose(new[] { Wifi("AAAA"), Wifi("CCCC", open: true) }, _now));
    }

    [Fact]
    public void AMissRestsTheBoardAndThreeLetAnotherGoFirst()
    {
        var auto = new WifiAutoConnect { LastAttached = "CCCC" };
        var both = new[] { Wifi("AAAA"), Wifi("CCCC") };
        for (int miss = 1; miss < WifiAutoConnect.PreferredMisses; miss++)
        {
            auto.Failed("CCCC", _now);
            Pass(14);
            Assert.Null(auto.Choose(both, _now));
            Pass(1);
            Assert.Equal("CCCC", auto.Choose(both, _now));
        }
        auto.Failed("CCCC", _now);
        Assert.Equal("AAAA", auto.Choose(both, _now));
        auto.Succeeded("CCCC");
        Assert.Equal("CCCC", auto.Choose(both, _now));
    }
}
