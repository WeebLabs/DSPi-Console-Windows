using DSPiConsole.Core.Link;
using DSPiConsole.Core.Protocol;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Core.Tests.Transport;

public class BandWriterTests
{
    private static byte[] Record(float gain, bool bypass = false)
    {
        var data = new byte[16];
        data[0] = 1; // peaking
        data[1] = bypass ? (byte)1 : (byte)0;
        BitConverter.GetBytes(1000f).CopyTo(data, 4);
        BitConverter.GetBytes(1.0f).CopyTo(data, 8);
        BitConverter.GetBytes(gain).CopyTo(data, 12);
        return data;
    }

    private static void WaitIdle(BandWriter writer, int timeoutMs = 2000)
    {
        Assert.True(SpinWait.SpinUntil(() => writer.IsIdle, timeoutMs), "BandWriter did not become idle");
    }

    [Fact]
    public void ABurstOnOneBandSendsTheNewestValue()
    {
        var fake = new DspDeviceTransportTests.FakeTransport();
        var started = new ManualResetEventSlim(false);
        var gate = new ManualResetEventSlim(false);
        int call = 0;
        fake.OnOut = (req, val, idx, data) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                started.Set();
                gate.Wait(2000);
            }
            return LinkStatus.Ok;
        };
        using var writer = new BandWriter(fake);
        writer.Write(0x0001, Record(1));
        Assert.True(started.Wait(2000));
        for (int g = 2; g <= 10; g++) writer.Write(0x0001, Record(g));
        gate.Set();
        WaitIdle(writer);

        Assert.Equal(2, fake.Outs.Count);
        Assert.Equal(Record(1), fake.Outs[0].Data);
        Assert.Equal(Record(10), fake.Outs[1].Data);
    }

    [Fact]
    public void BypassFoldsIntoPendingRecordAndRecordSupersedesBypass()
    {
        var fake = new DspDeviceTransportTests.FakeTransport();
        var started = new ManualResetEventSlim(false);
        var gate = new ManualResetEventSlim(false);
        int call = 0;
        fake.OnOut = (_, _, _, _) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                started.Set();
                gate.Wait(2000);
            }
            return LinkStatus.Ok;
        };
        using var writer = new BandWriter(fake);
        writer.Write(0x0000, Record(1));
        Assert.True(started.Wait(2000));

        writer.Write(0x0102, Record(5, bypass: false));
        writer.WriteBypass(0x0102, true);
        writer.WriteBypass(0x0203, true);
        writer.Write(0x0203, Record(-3, bypass: false));

        gate.Set();
        WaitIdle(writer);

        Assert.Equal(3, fake.Outs.Count);
        Assert.Equal(VC.FILTER.BAND.Number, fake.Outs[1].Request);
        Assert.Equal((ushort)0x0102, fake.Outs[1].Value);
        Assert.Equal((byte)1, fake.Outs[1].Data[1]);
        Assert.Equal(VC.FILTER.BAND.Number, fake.Outs[2].Request);
        Assert.Equal((ushort)0x0203, fake.Outs[2].Value);
        Assert.Equal((byte)0, fake.Outs[2].Data[1]);
    }

    [Fact]
    public void BusyRetriesAndPicksUpNewerPendingValue()
    {
        var fake = new DspDeviceTransportTests.FakeTransport();
        int attempt = 0;
        using var writer = new BandWriter(fake)
        {
            RetryDelay = TimeSpan.FromMilliseconds(5),
            BusyBudget = TimeSpan.FromMilliseconds(200),
        };
        fake.OnOut = (_, _, _, _) =>
        {
            int n = Interlocked.Increment(ref attempt);
            if (n == 1)
            {
                writer.Write(0x0001, Record(9));
                return LinkStatus.VcBusy;
            }
            return LinkStatus.Ok;
        };

        writer.Write(0x0001, Record(2));
        WaitIdle(writer);

        Assert.Equal(2, fake.Outs.Count);
        Assert.Equal(Record(2), fake.Outs[0].Data);
        Assert.Equal(Record(9), fake.Outs[1].Data);
    }

    [Fact]
    public void BusyBudgetExceededRequeuesAndRetriesAfterBackoff()
    {
        var fake = new DspDeviceTransportTests.FakeTransport();
        int attempt = 0;
        fake.OnOut = (_, _, _, _) => Interlocked.Increment(ref attempt) <= 3 ? LinkStatus.VcBusy : LinkStatus.Ok;
        using var writer = new BandWriter(fake)
        {
            RetryDelay = TimeSpan.FromMilliseconds(5),
            BusyBudget = TimeSpan.FromMilliseconds(1),
            BusyBackoff = TimeSpan.FromMilliseconds(20),
        };
        writer.Write(0x0001, Record(4));
        WaitIdle(writer);

        Assert.True(attempt >= 4);
    }

    [Fact]
    public void GenerationChangeDropsPendingWrites()
    {
        var fake = new DspDeviceTransportTests.FakeTransport();
        var started = new ManualResetEventSlim(false);
        var gate = new ManualResetEventSlim(false);
        int call = 0;
        fake.OnOut = (_, _, _, _) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                started.Set();
                gate.Wait(2000);
            }
            return LinkStatus.Ok;
        };
        using var writer = new BandWriter(fake);
        writer.Write(0x0001, Record(1));
        Assert.True(started.Wait(2000));
        writer.Write(0x0002, Record(2));
        fake.Connect(new DSPiDeviceInfo("S2", "p2"));
        gate.Set();
        WaitIdle(writer);

        Assert.Single(fake.Outs);
    }
}
