using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;
using DSPiConsole.Usb.Transport;

namespace DSPiConsole.ViewModels;

/// <summary>
/// The board's pin map, view-model side (pin_availability_query_spec.md 12.1;
/// the Mac's PinOwnership and PinPicker). The board owns every pin rule: a
/// picker lists what its function's availability reply allows and names who
/// holds the rest from the claim list. Nothing here decides availability.
/// </summary>
public partial class MainViewModel
{
    private PinMapSnapshot _pinSnapshot = PinMapSnapshot.Empty;
    private bool _pinMapHooked;

    /// <summary>The newest pin map, on the UI thread. Raised as
    /// <see cref="PinMapChanged"/> too, which the Hardware pages rebuild their
    /// pickers on.</summary>
    public PinMapSnapshot PinSnapshot
    {
        get => _pinSnapshot;
        private set
        {
            if (ReferenceEquals(_pinSnapshot, value)) return;
            _pinSnapshot = value;
            OnPropertyChanged();
            PinMapChanged?.Invoke();
        }
    }

    public event Action? PinMapChanged;

    private void HookPinMap()
    {
        if (_pinMapHooked) return;
        _pinMapHooked = true;
        _device.PinMap.Changed += (_, snap) => _dispatcher.TryEnqueue(() => PinSnapshot = snap);
    }

    /// <summary>What the pin map sweeps for this board.</summary>
    public PinMapShape PinShape => new(
        PinOutputs: NumOutputSlots,
        SpdifInputs: MultiSpdifSupported ? SpdifRxNumInputs : 1,
        I2sPairs: InputI2sSupported ? I2sMaxPairs : 0,
        CsTypes: ControlSurfacesSupported && CsCaps is { } caps
            ? Enumerable.Range(1, Math.Max(0, caps.Types.Length - 1)).Where(t => caps.Types[t].PinCount > 0).ToArray()
            : Array.Empty<int>());

    /// <summary>Board facts the owner names depend on.</summary>
    public PinNaming PinNaming => new(MultiSpdifSupported ? SpdifInputCount : 1, InputI2sSupported ? I2sMaxPairs : 1, CsNames);

    /// <summary>Re-read the pin map (any thread). A forced read ignores an
    /// unchanged generation.</summary>
    public void RefreshPinMap(bool force = false)
    {
        HookPinMap();
        _device.PinMap.UpdateShape(PinShape);
        _device.PinMap.RequestRefresh(force);
    }

    /// <summary>A pin view appeared: keep its availability answers fresh until
    /// <see cref="UnwatchPins"/>.</summary>
    public void WatchPins()
    {
        HookPinMap();
        _device.PinMap.Watch(PinShape);
    }

    public void UnwatchPins() => _device.PinMap.Unwatch();

    /// <summary>A Control Surfaces slot editor appeared: fetch every binding type for it.</summary>
    public void WatchCsPins(int slot)
    {
        HookPinMap();
        _device.PinMap.WatchCs(slot, PinShape);
    }

    public void UnwatchCsPins(int slot) => _device.PinMap.UnwatchCs(slot);

    // ── Reading the map ──

    public PinAvailability? PinAvail(PinAvailKey key) => PinSnapshot[key];

    /// <summary>The board's CS.BINDING_PIN_AVAIL for a slot and binding type.</summary>
    public PinAvailability? CsPinAvail(int slot, CsType type) => PinSnapshot.CsAvail(slot, (int)type);

    /// <summary>A pin to seed a binding with before the board has answered.</summary>
    public byte FallbackPin => PinSnapshot.State?.Gpios is { Count: > 0 } g ? g[0] : (byte)0;

    /// <summary>Why every pin picker is read-only, or null when the board answers.</summary>
    public string? PinMapUnavailableReason => PinSnapshot.UnavailableReason;

    /// <summary>Rows for a pin picker (see <see cref="PinOwners.Choices"/>).</summary>
    public IReadOnlyList<PinChoice> PinChoices(PinAvailability? avail, PinPickerMode mode, PinFunction function,
        int index, int? current, int role = 0, int? group = null, ulong extraFree = 0) =>
        PinOwners.Choices(avail, PinSnapshot.Claims, mode, function, index, current, PinNaming, role, group, extraFree);

    /// <summary>Rows for a single-key picker: claim mode while the function is
    /// in use (or <paramref name="willUse"/>), store mode while it is off.</summary>
    public IReadOnlyList<PinChoice> PinChoices(PinAvailKey key, int? current, bool? willUse = null, int role = 0, int? group = null)
    {
        var avail = PinAvail(key);
        bool inUse = willUse ?? avail?.InUse ?? true;
        return PinChoices(avail, inUse ? PinPickerMode.Claim : PinPickerMode.Store, key.Function, key.Index, current, role, group);
    }

    /// <summary>Active owners of a pin other than <paramref name="function"/>,
    /// or null.</summary>
    public string? PinOwner(int pin, PinFunction? function = null, int index = 0) =>
        PinOwners.Owner(PinSnapshot.Claims, pin, PinNaming, function, index);

    /// <summary>The name pickers and messages use for a claim's owner.</summary>
    public string PinOwnerName(PinClaim claim) => PinOwners.Name(claim, PinNaming);

    /// <summary>Owners for the Overview: every claim on a pin, active ones first.</summary>
    public IReadOnlyList<(string Name, PinCategory Category, bool Active)> PinClaimsForDisplay(int pin) =>
        PinSnapshot.ClaimsOn(pin)
            .OrderBy(c => c.Active ? 0 : 1)
            .Select(c => (PinOwnerName(c), c.Function?.Category() ?? PinCategory.Utility, c.Active))
            .ToArray();

    /// <summary>"Can't start …: (the function is on but its pins are held)" when
    /// a switched-off function's stored pins aren't all free (flag bit 3 clear),
    /// or null.</summary>
    public string? PinStartWarning(PinAvailKey key, string what)
    {
        if (PinAvail(key) is not { } a || a.InUse || a.StartOk || a.Flags.HasFlag(PinAvailFlags.Unassigned)) return null;
        return $"Can't {what} until its pin is free";
    }

    // ── Starts the user asks for ──

    /// <summary>
    /// "GPIO n is held by X" for a start refused with VC_ERR_PIN_IN_USE, from a
    /// fresh claim list. One GET; call it off the UI thread.
    /// </summary>
    public string? DescribePinConflict(IEnumerable<int> pins, PinFunction? function = null, int index = 0)
    {
        if (_device.Get(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var data) != LinkStatus.Ok
            || PinClaimsReply.Decode(data) is not { } reply) return null;
        return PinOwners.DescribeConflict(reply.Claims, pins, PinNaming, function, index);
    }

    /// <summary>
    /// Reports a refused start the way the Mac does: a refusal on pins names who
    /// holds them ("Can't start the I2S input: GPIO 14 is held by UART
    /// Control"); any other refusal is reported as usual. Off the UI thread.
    /// </summary>
    public void ReportStartRefusal(LinkStatus status, VendorCommand command, ushort value, string what,
        Func<IEnumerable<int>> pins, PinFunction? function = null, int index = 0)
    {
        if (status == LinkStatus.Ok) return;
        if (status != LinkStatus.VcPinInUse)
        {
            DeviceRefusal.Post(new VendorRefusal(command, value, status));
            return;
        }
        var who = DescribePinConflict(pins(), function, index);
        DeviceRefusal.Show($"Can't {what}: " + (who ?? "a pin it needs is in use"), who);
        RefreshPinMap(force: true);
    }

    /// <summary>The clock pair the I2S clocks run on (or would start on) now.</summary>
    public int[] ActiveI2sClockPins
    {
        get
        {
            bool slave = I2sClockPinMode == I2sClock.PinModeSplit && I2sClockMode == I2sClock.ModeSlave;
            int bck = slave ? I2sBckPinSlave : I2SBckPin;
            return [bck, bck + 1];
        }
    }

    // ── Restore substitutions ──

    /// <summary>Tell the user which functions the last restore (preset load,
    /// bulk apply) moved off their stored pins or switched off because a pin
    /// was taken. One GET; off the UI thread.</summary>
    public void ReportPinSubstitutions()
    {
        if (_device.Get(VC.SYS.PIN_STATE, 0, PinStateReply.Size, out var data) != LinkStatus.Ok
            || PinStateReply.Decode(data) is not { } state || state.SubstitutedFunctions.Count == 0) return;
        DeviceRefusal.Show("Pins changed on load: " + string.Join(", ", state.SubstitutedFunctions.Select(f => f.Title())),
            "The device replaced these functions' pins, or switched them off, because a stored pin was taken or invalid. Check them in Settings.",
            TimeSpan.FromSeconds(12));
    }
}
