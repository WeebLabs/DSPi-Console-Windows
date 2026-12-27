using DSPiConsole.Core.Link;
using DSPiConsole.Core.Link.Hub;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.Core.Tests.Live;

/// <summary>
/// The opt-in switches of the live command sweep (port of the Mac's
/// LiveCommandSweepTests). Every test skips unless its own variable is "1",
/// so a plain <c>dotnet test</c> touches no hardware.
/// </summary>
public static class LiveSweep
{
    /// <summary>The trait every live test carries: filter with
    /// <c>--filter Category=LiveHardware</c>.</summary>
    public const string Category = "LiveHardware";

    /// <summary>The GET / identity SET / setter / action sweep, the reply
    /// decoding check and the same sweep over DSPi Link. Writes to nearly every
    /// setting the board has (each one is put back).</summary>
    public const string CommandSweep = "DSPI_LIVE_SWEEP";

    /// <summary>The flash pass: names, save settings, presets, undo, sound reset,
    /// save holds, the whole-image SET. Writes flash.</summary>
    public const string FlashSweep = "DSPI_LIVE_FLASH_SWEEP";

    /// <summary>The audio pass: plays a quiet 1 kHz tone into one output.</summary>
    public const string AudioSweep = "DSPI_LIVE_AUDIO_SWEEP";

    /// <summary>Where the command sweep's report is written (default: the temp folder).</summary>
    public const string ReportPath = "DSPI_SWEEP_REPORT";

    /// <summary>Optional: the USB serial of the board every pass opens, when
    /// more than one DSPi is connected. Without it the first board is used.</summary>
    public const string SweepSerial = "DSPI_SWEEP_SERIAL";

    /// <summary>A backup file written by the flash pass: when set to its path,
    /// <c>RestoreFlashBackup</c> writes that state back to the board (the way to
    /// recover from a flash pass that died half way).</summary>
    public const string FlashRestore = "DSPI_LIVE_FLASH_RESTORE";

    public static bool Enabled(string variable) => Environment.GetEnvironmentVariable(variable) == "1";

    public static string? Value(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } v ? v : null;
}

/// <summary>A fact that skips unless <paramref name="variable"/> is set to 1.
/// xUnit 2 has no runtime skip, so the decision is made here, when the test is
/// discovered: the same <c>Skip</c> the suite's other board tests use, made
/// conditional.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LiveSweepFactAttribute : FactAttribute
{
    /// <param name="takesPath">The variable holds a file path rather than 1:
    /// the test runs when it is set to anything.</param>
    public LiveSweepFactAttribute(string variable, string what, bool takesPath = false)
    {
        bool on = takesPath ? LiveSweep.Value(variable) != null : LiveSweep.Enabled(variable);
        if (!on)
            Skip = takesPath
                ? $"Opt-in live hardware test ({what}): set {variable}=<backup file> to run it against a connected DSPi, with DSPi Console closed."
                : $"Opt-in live hardware test ({what}): set {variable}=1 to run it against a connected DSPi, with DSPi Console closed.";
    }
}

/// <summary>
/// The first USB DSPi (or the one <c>DSPI_SWEEP_SERIAL</c> names), opened the way the app opens it (LinkNetwork): a
/// <see cref="DspDevice"/> over <see cref="HubLocalTransport"/> (the local UI's
/// session 1 on this PC's hub) over <see cref="UsbTransport"/>. The hub here is
/// a throwaway one (temp pairing store, no names file), and the composite and
/// Wi-Fi layers are left out: they only pick which link a device is reached on.
/// DSPi Console must be closed, as it holds the board's vendor interface.
/// </summary>
internal sealed class LiveBoard : IDisposable
{
    private readonly string _dir;
    private readonly UsbTransport _usb;

    public LinkAuthStore Auth { get; }
    public LinkHub Hub { get; }
    public DspDevice Device { get; }

    private LiveBoard()
    {
        _dir = Path.Combine(Path.GetTempPath(), "dspi-live-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Auth = new LinkAuthStore(Path.Combine(_dir, "link-auth.json"));
        Hub = new LinkHub(LinkPolicy.Embedded ?? LinkPolicy.Empty, Auth, new DeviceRegistry(null));
        _usb = new UsbTransport();
        Device = new DspDevice(new HubLocalTransport(_usb, Hub));
        Device.StartMonitoring();
    }

    /// <summary>Opens the board and waits until it answers on the paged
    /// protocol with its command list read. Throws with the reason otherwise:
    /// the test was opted into, so a missing board is a failure, not a skip.</summary>
    public static LiveBoard Open(TimeSpan? timeout = null)
    {
        var board = new LiveBoard();
        try
        {
            var wait = timeout ?? TimeSpan.FromSeconds(20);
            if (LiveSweep.Value(LiveSweep.SweepSerial) is { } serial) board.Select(serial, wait);
            WaitReady(board.Device, wait);
            if (LiveSweep.Value(LiveSweep.SweepSerial) is { } want && board.Device.SelectedDeviceInfo?.Serial != want)
                throw new InvalidOperationException(
                    $"{LiveSweep.SweepSerial}={want} but the open board is {board.Device.SelectedDeviceInfo?.Serial ?? "none"}.");
            return board;
        }
        catch
        {
            board.Dispose();
            throw;
        }
    }

    /// <summary>Switches the USB transport to the board with this serial.</summary>
    private void Select(string serial, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_usb.AvailableDevices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase)) is { } info)
            {
                _usb.SelectDevice(info);
                return;
            }
            Thread.Sleep(50);
        }
        throw new InvalidOperationException(
            $"No DSPi with serial {serial} ({LiveSweep.SweepSerial}) was found; connected: "
            + string.Join(", ", _usb.AvailableDevices.Select(d => d.Serial)));
    }

    internal static void WaitReady(DspDevice device, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (device.IsConnected && device.Protocol is VendorProtocolState.Legacy or VendorProtocolState.Unsupported)
                throw new InvalidOperationException(
                    "The connected DSPi does not speak the 1.1.7 paged protocol: the live sweep needs firmware 1.1.7.");
            if (device.IsConnected && device.Protocol == VendorProtocolState.Paged
                && (device.Commands != null || device.LoadCommands())
                && device.Get(VC.SYS.PLATFORM, 0, 7, out var platform) == LinkStatus.Ok && platform.Length >= 4)
                return;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException(
            $"No DSPi answered within {timeout.TotalSeconds:0} s. Close DSPi Console (it holds the board's vendor interface) "
            + $"and connect one board on firmware 1.1.7. Last error: {device.ErrorMessage ?? "none"}.");
    }

    /// <summary>Sizes the facade's channel map from the board's bulk header
    /// (bytes 2, 3, 4: channels, outputs, inputs), as the view model does.</summary>
    public static void ApplyShape(DspDevice device, int channels, int outputs, int inputs)
    {
        device.NumChannels = channels;
        device.NumOutputChannels = outputs;
        device.NumInputChannels = inputs;
    }

    public void Dispose()
    {
        try { Device.StopMonitoring(); } catch { }
        // Any device wrapper still waiting for its finalizer must run it while
        // the libusb context is alive: one run after the context is freed
        // crashes the test host (0xC0000005 in UnrefDevice), killing a later
        // test before its restore can run.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        try { Device.Dispose(); } catch { }
        try { Hub.Dispose(); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }
}

/// <summary>
/// The board again, from a networked client: this PC's hub shared on a free
/// port with no DNS-SD advertisement, and a <see cref="NetworkTransport"/>
/// connected over 127.0.0.1 and bound to the same board the USB side opened
/// (matched by serial), with a <see cref="DspDevice"/> on top. Port of the
/// Mac's testEveryCommandOverLink setup.
///
/// <para>The production <see cref="LinkServer"/> listens on every interface
/// (it is a LAN hub) and admits any peer on the local subnet, and that default
/// is left alone. So the throwaway hub is put in PIN mode before it starts
/// listening, the test pairs itself in-process (the pairing window is open only
/// while nothing listens, and closed straight after), and the resulting admin
/// token exists only in this process and a temp file deleted on dispose. A LAN
/// peer reaching the port meets PIN mode with no pairing window: it can read
/// the hub info but cannot open a session.</para>
/// </summary>
internal sealed class LinkLoopback : IDisposable
{
    private readonly LinkSharing _sharing;
    private readonly string _tokenPath;

    public DspDevice Device { get; }
    public string Endpoint { get; }
    public string Serial { get; }

    private LinkLoopback(LinkSharing sharing, string tokenPath, DspDevice device, string endpoint, string serial)
    {
        _sharing = sharing;
        _tokenPath = tokenPath;
        Device = device;
        Endpoint = endpoint;
        Serial = serial;
    }

    public static LinkLoopback Open(LiveBoard board, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(20);
        var sharing = new LinkSharing(board.Hub, new NoAdvertiser(), null);
        var tokenPath = Path.Combine(Path.GetTempPath(), $"dspi-live-sweep-tokens-{Guid.NewGuid():N}.dat");
        DspDevice? device = null;
        try
        {
            // PIN mode and an admin token only this test holds, before the
            // server listens.
            board.Auth.AuthMode = LinkAuthMode.Pin;
            var pin = board.Auth.BeginPairing();
            var paired = board.Auth.Pair(pin, "Live sweep", LinkRole.Admin, "127.0.0.1");
            board.Auth.CancelPairing();
            if (!paired.Succeeded || paired.Token is not { } token)
                throw new InvalidOperationException($"Could not pair the test client with the throwaway hub: {paired.Failure}");
            var tokens = new LinkTokenStore(tokenPath);
            var hubId = board.Auth.HubId.ToString().ToLowerInvariant();
            tokens.SetToken(hubId, token);
            if (!sharing.Start(0) || sharing.BoundPort is not { } port)
                throw new InvalidOperationException($"Could not share the hub: {sharing.LastError}");
            var net = new NetworkTransport(new LinkClient(appVersion: "live-sweep"), hubId,
                "Sweep hub", tokens, "Live sweep");
            device = new DspDevice(net);
            var endpoint = new LinkEndpoint("127.0.0.1", port);
            net.Connect(endpoint);

            var deadline = DateTime.UtcNow + wait;
            // The board the USB side opened, not whichever the hub lists first.
            var want = board.Device.SelectedDeviceInfo?.Serial
                ?? throw new InvalidOperationException("The USB side has no board open.");
            while (!net.AvailableDevices.Any(d => d.Serial == want) && DateTime.UtcNow < deadline) Thread.Sleep(20);
            var serial = net.AvailableDevices.FirstOrDefault(d => d.Serial == want)?.Serial
                ?? throw new InvalidOperationException($"The hub did not list board {want} over DSPi Link (listed: "
                    + string.Join(", ", net.AvailableDevices.Select(d => d.Serial)) + ").");
            net.Bind(serial);
            LiveBoard.WaitReady(device, deadline - DateTime.UtcNow > TimeSpan.FromSeconds(5) ? deadline - DateTime.UtcNow : TimeSpan.FromSeconds(5));
            return new LinkLoopback(sharing, tokenPath, device, $"ws://127.0.0.1:{port}", serial);
        }
        catch
        {
            try { device?.Dispose(); } catch { }
            try { sharing.Dispose(); } catch { }
            try { File.Delete(tokenPath); } catch { }
            throw;
        }
    }

    public void Dispose()
    {
        try { Device.Dispose(); } catch { }
        try { _sharing.Dispose(); } catch { }
        try { File.Delete(_tokenPath); } catch { }
    }

    /// <summary>Nothing goes on the network beyond the loopback socket.</summary>
    private sealed class NoAdvertiser : IDnsSdAdvertiser
    {
        public bool IsAdvertising => false;
        public void Start(string name, int port, LinkTxtRecord txt) { }
        public void Update(string name, LinkTxtRecord txt) { }
        public void Stop() { }
        public void Dispose() { }
    }
}
