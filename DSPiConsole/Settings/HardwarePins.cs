using System;
using System.Collections.Generic;
using System.Linq;
using DSPiConsole.Core.Models;
using DSPiConsole.ViewModels;

namespace DSPiConsole.Settings;

/// <summary>One GPIO, the feature holding it, and the page that feature is set
/// on, from the board's claim list (SYS.PIN_CLAIMS). <see cref="Label"/> is the
/// owner name the pickers show, so the Overview and a picker can't disagree
/// about a pin. <see cref="Active"/> is false for the stored pin of a function
/// that is off: it blocks nothing.</summary>
internal readonly record struct PinAssignment(byte Pin, string Label, PinCategory Category, string PageId, bool Active = true);

/// <summary>
/// Cross-page pin helpers for the Hardware category. The board owns every pin
/// rule (pin_availability_query_spec.md): which pins a function may take comes
/// from its availability reply through <see cref="MainViewModel.PinChoices(DSPiConsole.Usb.PinAvailKey, int?, bool?, int, int?)"/>,
/// and who holds a pin from the claim list here. Nothing in this file decides
/// whether a pin is free.
/// </summary>
internal static class HardwarePins
{
    // The pages that own a GPIO, by the id each registers with the settings
    // registry, so a claim reads as "who holds it and where you change it".
    private const string PageOutputs = "hardware.output-assignment";
    private const string PageMasterClock = "hardware.master-clock";
    private const string PageI2s = "hardware.i2s";
    private const string PageAdat = "hardware.adat";
    private const string PageSpdif = "hardware.spdif-input";
    private const string PageControlInterfaces = "hardware.control-interfaces";
    private const string PageDacMute = "hardware.dac-mute";
    private const string PageControlSurfaces = "control.surfaces";
    private const string PageControlAux = "control.aux";

    private static MainViewModel? _vm;

    /// <summary>Raised (on the UI thread) whenever the board's pin map changes:
    /// a pin SET, a function switched on or off, a restore, or a change made
    /// from elsewhere (front panel, another console). Every Hardware page
    /// rebuilds its pickers on it.</summary>
    public static event Action? PinAssignmentsChanged;

    /// <summary>Connects the broadcast to the view model's pin map (once, by the
    /// Settings shell).</summary>
    public static void Attach(MainViewModel vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm != null) _vm.PinMapChanged -= Raise;
        _vm = vm;
        vm.PinMapChanged += Raise;
    }

    private static void Raise() => PinAssignmentsChanged?.Invoke();

    /// <summary>A page committed a pin change: re-read the board's map now
    /// rather than wait for its PIN_MAP_CHANGED. The pages relabel when the new
    /// map arrives.</summary>
    public static void RaisePinAssignmentsChanged() => _vm?.RefreshPinMap(force: true);

    /// <summary>The page a claim's function is set on.</summary>
    public static string PageOf(MainViewModel vm, PinClaim claim) => claim.Function switch
    {
        PinFunction.Output or PinFunction.PwmOut => PageOutputs,
        PinFunction.I2sClock or PinFunction.I2sRx => PageI2s,
        PinFunction.Mck => PageMasterClock,
        PinFunction.AdatTx or PinFunction.AdatRx => PageAdat,
        PinFunction.SpdifRx => PageSpdif,
        PinFunction.UartCtrl or PinFunction.I2cCtrl => PageControlInterfaces,
        PinFunction.DacMute => PageDacMute,
        PinFunction.ControlSurface => claim.Index < vm.CsBindings.Count && vm.CsBindings[claim.Index].IsAux
            ? PageControlAux : PageControlSurfaces,
        _ => PageOutputs,
    };

    /// <summary>
    /// Pin to its active owner(s), other than <paramref name="exclude"/> at
    /// <paramref name="index"/>. A pin with several owners (ADAT loopback,
    /// shared buttons) lists them all, with the first owner's page.
    /// </summary>
    public static IReadOnlyDictionary<byte, PinAssignment> BuildAssignmentMap(MainViewModel vm,
        PinFunction? exclude = null, int index = 0)
    {
        var owners = new Dictionary<byte, PinAssignment>();
        foreach (var claim in vm.PinSnapshot.Claims)
        {
            if (!claim.Active) continue;
            if (exclude is { } f && claim.IsOwnedBy(f, index)) continue;
            var name = vm.PinOwnerName(claim);
            if (owners.TryGetValue(claim.Gpio, out var held))
            {
                if (!held.Label.Split(", ").Contains(name))
                    owners[claim.Gpio] = held with { Label = held.Label + ", " + name };
                continue;
            }
            owners[claim.Gpio] = new PinAssignment(claim.Gpio, name,
                claim.Function?.Category() ?? PinCategory.Utility, PageOf(vm, claim));
        }
        return owners;
    }

    /// <summary>Every claim, active ones first, then by pin: the Pin Overview
    /// lists stored pins too.</summary>
    public static IReadOnlyList<PinAssignment> AllAssignments(MainViewModel vm) =>
        vm.PinSnapshot.Claims
            .OrderBy(c => c.Active ? 0 : 1).ThenBy(c => c.Gpio)
            .Select(c => new PinAssignment(c.Gpio, vm.PinOwnerName(c),
                c.Function?.Category() ?? PinCategory.Utility, PageOf(vm, c), c.Active))
            .ToArray();

    /// <summary>The GPIOs the board has that some function can use (SYS.PIN_STATE).</summary>
    public static IReadOnlyList<byte> BoardGpios(MainViewModel vm) =>
        vm.PinSnapshot.State?.Gpios ?? Array.Empty<byte>();

    /// <summary>Output-row metadata. Each row knows its slot index, its visible
    /// name and detail label, the colour used for the row's dot, and its
    /// factory-default pin.</summary>
    public sealed record PinOutput(
        int Id, string Name, string Detail, string Icon,
        byte DefaultPin, Windows.UI.Color Color, int SlotIndex);

    private static readonly PinOutput[] OutputsRp2350 =
    [
        new(0, PinIO.SlotName(0), "OUT 1/2", "", 6,
            Windows.UI.Color.FromArgb(255, 69, 194, 163), 0),
        new(1, PinIO.SlotName(1), "OUT 3/4", "", 7,
            Windows.UI.Color.FromArgb(255, 240, 196, 89), 1),
        new(2, PinIO.SlotName(2), "OUT 5/6", "", 8,
            Windows.UI.Color.FromArgb(255, 89, 140, 242), 2),
        new(3, PinIO.SlotName(3), "OUT 7/8", "", 9,
            Windows.UI.Color.FromArgb(255, 217, 115, 140), 3),
    ];

    private static readonly PinOutput[] OutputsRp2040 =
    [
        new(0, PinIO.SlotName(0), "OUT 1/2", "", 6,
            Windows.UI.Color.FromArgb(255, 69, 194, 163), 0),
        new(1, PinIO.SlotName(1), "OUT 3/4", "", 7,
            Windows.UI.Color.FromArgb(255, 240, 196, 89), 1),
    ];

    /// <summary>Get the platform-correct list of audio output rows.</summary>
    public static IReadOnlyList<PinOutput> AllPinOutputs(string platform) =>
        platform == "RP2350" ? OutputsRp2350 : OutputsRp2040;
}
