using System.Reflection;
using DSPiConsole.Core.Link;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;
using static DSPiConsole.Core.Tests.Transport.DspDeviceTransportTests;

namespace DSPiConsole.Core.Tests.Transport;

/// <summary>
/// Every write the app makes sends a payload length the registry allows. The
/// paged transport refuses any other locally, so a wrong length would fail
/// silently on the board. Every public method of <see cref="DspDevice"/> is
/// called with plain arguments, and none may be refused for its length.
/// </summary>
public class SetPayloadLengthTests
{
    private static readonly DSPiDeviceInfo Board = new("TEST", "DSPi");

    private static object? Arg(ParameterInfo p)
    {
        if (p.HasDefaultValue) return p.DefaultValue;
        var t = p.ParameterType;
        if (t == typeof(string)) return "Name";
        if (t.IsArray) return Array.CreateInstance(t.GetElementType()!, 8);
        if (t == typeof(ReadOnlySpan<byte>) || t.IsByRef || t.IsPointer) return null;
        if (t.IsValueType) return Activator.CreateInstance(t);
        try { return Activator.CreateInstance(t); } catch { return null; }
    }

    [Fact]
    public void NoWriteIsRefusedForItsLength()
    {
        var t = new FakeTransport();
        var d = new DspDevice(t);
        t.Connect(Board);
        // Reads answer a zeroed reply of the asked length, so read-modify-writes go ahead.
        t.OnIn = (_, _, length) => (LinkStatus.Ok, new byte[length]);

        var refused = new List<string>();
        string current = "";
        d.LengthRefused = (command, length) =>
            refused.Add($"{current}: {VendorCommandRegistry.Info(command)?.Name ?? command.ToString()} with {length} bytes");

        // The control: a float SET with one byte is caught.
        current = "control";
        Assert.Equal(LinkStatus.VcLength, d.Set(VC.ROUTE.MASTER_VOLUME, 0, new byte[1]));
        Assert.Single(refused);
        refused.Clear();

        int called = 0;
        foreach (var m in typeof(DspDevice).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName || m.ContainsGenericParameters) continue;
            if (m.Name is "Dispose" or "Disconnect" or "Reconnect" or "EnterBootloader" or "Start" or "Stop") continue;
            var ps = m.GetParameters();
            if (ps.Any(p => p.ParameterType.IsByRef || p.ParameterType.IsByRefLike || p.ParameterType.IsPointer)) continue;
            if (ps.Any(p => typeof(Delegate).IsAssignableFrom(p.ParameterType))) continue;
            object?[] args;
            try { args = ps.Select(Arg).ToArray(); } catch { continue; }
            current = m.Name;
            try
            {
                var r = m.Invoke(d, args);
                if (r is Task task) task.Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
            called++;
        }

        Assert.True(called > 100, $"only {called} methods were called");
        Assert.Empty(refused);
    }
}
