using DSPiConsole.Core.Models;

namespace DSPiConsole.Core.Tests;

public class DacHwMuteConfigTests
{
    private static readonly DacHwMuteConfig Known =
        new DacHwMuteConfig().With(enabled: true, activeLow: true, pin: 22, holdMs: 20, releaseMs: 80);

    [Fact]
    public void AMuteThatIsOffKeepsItsKnownPinAndTimes()
    {
        var off = Known.UpdatedFrom(new DacHwMuteConfig().With(enabled: false, activeLow: false, pin: 0, holdMs: 0, releaseMs: 0));
        Assert.False(off.Enabled);
        Assert.Equal(Known.With(enabled: false).ToWireBytes(), off.ToWireBytes());
    }

    [Fact]
    public void AnythingElseReportedIsTaken()
    {
        var on = Known.With(pin: 26, holdMs: 5);
        Assert.Equal(on.ToWireBytes(), Known.UpdatedFrom(on).ToWireBytes());
        // Off, but with a pin of its own: a real reply, not the blank one.
        var stored = Known.With(enabled: false, pin: 27);
        Assert.Equal(stored.ToWireBytes(), Known.UpdatedFrom(stored).ToWireBytes());
    }
}
