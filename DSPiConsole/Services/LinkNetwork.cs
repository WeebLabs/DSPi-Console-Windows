using DSPiConsole.Core.Link;
using DSPiConsole.Core.Link.Hub;
using DSPiConsole.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Transport;
using DSPiConsole.Usb.Transport.Ble;
using DSPiConsole.Usb.Transport.Wifi;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.System.Power;

namespace DSPiConsole.Services;

/// <summary>
/// DSPi Link as the app uses it: the transport the view model's device sits
/// on (boards here plus devices other hubs share), the hub browser feeding it,
/// the stored pairing tokens, and this PC's own hub, which the local UI
/// always goes through as session 1 whether or not sharing is on. One per app.
/// </summary>
public sealed class LinkNetwork : IDisposable
{
    public static LinkNetwork Shared { get; } = new();

    public LinkTokenStore Tokens { get; } = new();
    public LinkHubBrowser Browser { get; }
    public CompositeTransport Transport { get; }

    /// <summary>This PC's hub: its identity, access mode and paired clients.</summary>
    public LinkAuthStore Auth { get; }
    public LinkHub Hub { get; }
    /// <summary>The hub's server and advertisement ("Share Devices on This Network").</summary>
    public LinkSharing Sharing { get; }

    /// <summary>Wi-Fi devices on the network (radio builds): DISCOVER rounds and DNS-SD.</summary>
    public WifiDiscovery WifiDiscovery { get; }
    /// <summary>One Wi-Fi path per adopted (or open-mode) device, for the composite's routes.</summary>
    public WifiLinkCoordinator WifiLinks { get; }

    /// <summary>One Bluetooth path per device with Bluetooth control on. Leaves
    /// this PC's Bluetooth alone until there is one.</summary>
    public BleLinkCoordinator BluetoothLinks { get; }

    /// <summary>The name this PC gives hubs (hello, pairing): the computer's name.</summary>
    public static string ClientName => Environment.MachineName;

    private LinkNetwork()
    {
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSPiConsole");
        LinkLog.Path = System.IO.Path.Combine(folder, "link.log");
        Auth = new LinkAuthStore(System.IO.Path.Combine(folder, "link-auth.json"));
        Hub = new LinkHub(LinkPolicy.Embedded ?? LinkPolicy.Empty, Auth,
            new DeviceRegistry(System.IO.Path.Combine(folder, "link-device-names.json")));
        LinkSessionHandler.AppVersion = AppInfo.Version;
        Sharing = new LinkSharing(Hub, new WindowsDnsSdAdvertiser(), System.IO.Path.Combine(AppContext.BaseDirectory, "Web"));
        Transport = new CompositeTransport(new HubLocalTransport(new UsbTransport(), Hub), Tokens, (hubId, hub) =>
            new NetworkTransport(new LinkClient(appVersion: AppInfo.Version), hubId, hub.Name, Tokens, ClientName, IsUiThread));
        // Our own hub never lists itself.
        Browser = new LinkHubBrowser(new WindowsDnsSdBrowser()) { OwnHubId = Auth.HubId.ToString() };
        Browser.HubsChanged += (_, hubs) => Transport.UpdateHubs(hubs);
        Transport.HubUnreachable += (_, hubId) => Browser.Reresolve(hubId);

        WifiDiscovery = WifiDiscovery.CreateDefault();
        var identity = WifiClientIdentity.Current();
        WifiLinks = WifiLinkCoordinator.CreateDefault(WifiDeviceRecords.Shared, WifiTokenStore.Shared, identity);
        WifiLinks.Follow(WifiDiscovery);
        Transport.LastAttachedSerial = AppSettings.Instance.LastAttachedSerial;
        // With no device, a board that comes up is found within about a second.
        WifiDiscovery.FastRounds = true;
        Transport.Connected += (_, _) => WifiDiscovery.FastRounds = false;
        Transport.Disconnected += (_, _) => WifiDiscovery.FastRounds = true;
        Transport.AttachWifi(WifiLinks);
        // The same client ID on both links, so the device sees one controller.
        BluetoothLinks = BleLinkCoordinator.CreateDefault(BleDeviceRecords.Shared, WifiTokenStore.Shared, identity);
        Transport.AttachBluetooth(BluetoothLinks);
        // The first adoption starts discovery; forgetting the last may stop it.
        WifiDeviceRecords.Shared.Changed += (_, _) => ApplyWifiDiscoveryRule();
    }

    private bool _started;

    /// <summary>Nothing goes on the network for Wi-Fi until a device has been
    /// adopted on this PC or Find Hubs Automatically is on (which also lists
    /// open-mode DSPi units), as on the Mac. A device held over Wi-Fi stays
    /// connected when discovery stops.</summary>
    private void ApplyWifiDiscoveryRule()
    {
        if (!_started) return;
        bool wanted = WifiDeviceRecords.Shared.All.Count > 0 || AppSettings.Instance.LinkLookForHubs;
        if (wanted)
        {
            WifiDiscovery.KnownAddresses = WifiDeviceRecords.Shared.All
                .Where(r => r.LastHost != null)
                .Select(r => new WifiAddress(r.LastHost!, r.Port))
                .ToList();
            if (!WifiDiscovery.IsRunning)
            {
                LinkLog.Write("wifi: discovery on");
                WifiDiscovery.Start();
            }
        }
        else if (WifiDiscovery.IsRunning)
        {
            LinkLog.Write("wifi: discovery off");
            WifiDiscovery.Stop();
        }
    }

    /// <summary>True on a thread with a dispatcher (a window's UI thread): a
    /// GET there must not wait on the network for long.</summary>
    private static bool IsUiThread() => DispatcherQueue.GetForCurrentThread() != null;

    /// <summary>Applies the Networking settings: discovery on or off, and the
    /// hubs added by address.</summary>
    public void ApplySettings()
    {
        var s = AppSettings.Instance;
        Browser.Enabled = s.LinkLookForHubs;
        Browser.SetManual(s.LinkManualHubs ?? new List<string>());
        ApplyWifiDiscoveryRule();
    }

    /// <summary>Called once the main window can show dialogs.</summary>
    public void Start(Func<LinkPairingRequest, Task<string?>> pairingPrompt)
    {
        Transport.PairingPrompt = pairingPrompt;
        _started = true;
        ApplySettings();
        BluetoothLinks.Start();
        PowerManager.SystemSuspendStatusChanged += (_, _) =>
        {
            if (PowerManager.SystemSuspendStatus == SystemSuspendStatus.Entering) Transport.SystemSuspending();
            else Transport.SystemResumed();
        };
        var s = AppSettings.Instance;
        LinkLog.Write($"app: launch; find hubs {(s.LinkLookForHubs ? "on" : "off")}, {s.LinkManualHubs?.Count ?? 0} hub(s) by address" +
                      (s.LinkSharingEnabled ? ", resuming sharing" : ""));
        if (s.LinkSharingEnabled)
            lock (_sharingLock) _sharingStart = Task.Run(() => Sharing.Start(SharingPort));
    }

    /// <summary>The address a client on the LAN would type, best effort: a
    /// private IPv4 on an interface that's up.</summary>
    public static string? LanAddress()
    {
        string? any = null;
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var b = a.Address.GetAddressBytes();
                    bool rfc1918 = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                    if (rfc1918) return a.Address.ToString();
                    any ??= a.Address.ToString();
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        return any;
    }

    private readonly object _sharingLock = new();
    private Task _sharingStart = Task.CompletedTask;

    /// <summary>The saved port, kept in range (a hand-edited settings file
    /// could hold anything).</summary>
    public static int SharingPort => Math.Clamp(AppSettings.Instance.LinkSharingPort, 1024, 65535);

    /// <summary>Turns sharing on or off and remembers the choice, whether or
    /// not a start succeeds: a port that's taken now may be free at the next
    /// launch, and the page shows why it failed (<see cref="LinkSharing.LastError"/>).
    /// Waits for the launch's own start, so an "off" can't be overtaken by it.</summary>
    public bool SetSharing(bool on)
    {
        Task launch;
        lock (_sharingLock) launch = _sharingStart;
        try { launch.Wait(); } catch (AggregateException) { }
        AppSettings.Instance.LinkSharingEnabled = on;
        AppSettings.Instance.Save();
        if (on) return Sharing.Start(SharingPort);
        Sharing.Stop();
        return false;
    }

    /// <summary>First thing at exit, while the board is still attached: clients
    /// hear 4003 (hub shutting down) rather than the board disappearing, and
    /// the advertisement is withdrawn once, not re-registered without it.</summary>
    public void StopSharingForExit()
    {
        try { Sharing.Dispose(); }
        catch (Exception ex) { LinkLog.Write($"hub: stopping sharing at exit threw {ex.GetType().Name}"); }
        // BYE to a device held over Wi-Fi or Bluetooth, so the next Console connects with no prompt.
        try { Transport.ReleaseWifiForQuit(); }
        catch (Exception ex) { LinkLog.Write($"wifi: release at exit threw {ex.GetType().Name}"); }
    }

    public void Dispose()
    {
        WifiDiscovery.Dispose();
        WifiLinks.Dispose();
        BluetoothLinks.Dispose();
        Browser.Dispose();
        Sharing.Dispose();
        Hub.Dispose();
    }
}
