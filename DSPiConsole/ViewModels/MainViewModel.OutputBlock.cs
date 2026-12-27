using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Link;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Which main outputs run: a switch and a count (<see cref="OutputBlock"/>). The
/// device answers a change at once and makes it a moment later, so the state is
/// what runs now plus the change it has accepted.
/// </summary>
public partial class MainViewModel
{
    private OutputBlock _outputBlock = new(true, 4);
    private OutputBlock? _pendingOutputBlock;

    /// <summary>Raised (as a property name) when the switch, the count or a pending change moves.</summary>
    public const string OutputBlockProperty = nameof(CurrentOutputBlock);

    /// <summary>What runs now.</summary>
    public OutputBlock CurrentOutputBlock => _outputBlock;

    /// <summary>A change the device has accepted and not made yet.</summary>
    public OutputBlock? PendingOutputBlock => _pendingOutputBlock;

    /// <summary>The switch and count once an accepted change has been made. The device
    /// judges further changes against this, not against what runs now.</summary>
    public OutputBlock EventualOutputBlock => _pendingOutputBlock ?? _outputBlock;

    /// <summary>OUTPUT.ENABLE exists in RP2350 builds only.</summary>
    public bool OutputSwitchSupported => Has(VC.OUTPUT.ENABLE);

    /// <summary>The slot runs now, or will once an accepted change has been made. Any
    /// other slot only stores its type, pins and PWM level.</summary>
    public bool OutputSlotInUse(int slot) => _outputBlock.Uses(slot) || EventualOutputBlock.Uses(slot);

    /// <summary>The slot is set up for nothing now. The first slot never stops: it is the
    /// device's timing reference and runs with no pin while the switch is off.</summary>
    public bool OutputSlotStopped(int slot) => slot > 0 && !_outputBlock.Uses(slot);

    private bool AnySlotInUseIs(OutputSlotType type) =>
        Enumerable.Range(0, NumOutputSlots).Any(s => _outputSlotTypes[s] == type && OutputSlotInUse(s));

    private void SeedOutputBlockFromBulk(BulkParams bp) =>
        PublishOutputBlock(new OutputBlock(!OutputSwitchSupported || !bp.OutputsSwitchedOff,
            bp.OutputSlotCount is > 0 and var n ? Math.Min((int)n, NumOutputSlots) : NumOutputSlots),
            // A change still being made is not in the bulk image yet; its own wait ends it.
            _outputBlockWaits > 0 ? _pendingOutputBlock : null);

    /// <summary>Waits under way in <see cref="AwaitOutputBlock"/>.</summary>
    private int _outputBlockWaits;

    /// <summary>UI thread.</summary>
    private void PublishOutputBlock(OutputBlock live, OutputBlock? pending)
    {
        if (pending == live) pending = null;
        if (live == _outputBlock && pending == _pendingOutputBlock) return;
        (_outputBlock, _pendingOutputBlock) = (live, pending);
        OnPropertyChanged(OutputBlockProperty);
        OnPropertyChanged(nameof(AnySlotIsI2S));
        OnPropertyChanged(nameof(AnySlotIsPwm));
    }

    public byte SetOutputsEnabled(bool on) => SetOutputBlock(b => b with { On = on }, () => _device.SetOutputsEnabled(on));

    public byte SetOutputSlotCount(int count) => SetOutputBlock(b => b with { Count = count }, () => _device.SetOutputSlotCount(count));

    /// <summary>Off the UI thread. An accepted change is live only after
    /// <see cref="AwaitOutputBlock"/>.</summary>
    private byte SetOutputBlock(Func<OutputBlock, OutputBlock> change, Func<byte> send)
    {
        var before = EventualOutputBlock;
        var status = send();
        if (status != PinConfigResult.Success) return status;
        var after = change(before);
        if (after != before)
            RecordIoUndo(() =>
                {
                    if (before.On != after.On) { SetOutputsEnabled(before.On); AwaitOutputBlock(on: before.On); }
                    if (before.Count != after.Count) { SetOutputSlotCount(before.Count); AwaitOutputBlock(count: before.Count); }
                },
                c =>
                {
                    if (c.OutputsOn != null) c.OutputsOn = before.On;
                    c.OutputCount = before.Count;
                });
        OnUiThread(() => PublishOutputBlock(_outputBlock, change(EventualOutputBlock)));
        return status;
    }

    /// <summary>Wait (bounded) until the device has made an accepted change, then
    /// publish what runs and re-read the pin map. Blocking.</summary>
    public bool AwaitOutputBlock(bool? on = null, int? count = null, int timeoutMs = 3000)
    {
        bool Matches(OutputBlock b) => (on == null || b.On == on) && (count == null || b.Count == count);
        bool hasSwitch = OutputSwitchSupported;
        ulong connection = _device.Transport.Generation;
        var clock = Stopwatch.StartNew();
        OutputBlock? live;
        Interlocked.Increment(ref _outputBlockWaits);
        try
        {
            live = _device.GetOutputBlock(hasSwitch);
            while (!(live is { } l && Matches(l)) && clock.ElapsedMilliseconds < timeoutMs && _device.Transport.Generation == connection)
            {
                Thread.Sleep(30);
                live = _device.GetOutputBlock(hasSwitch);
            }
        }
        finally { Interlocked.Decrement(ref _outputBlockWaits); }
        if (_device.Transport.Generation != connection) return false;
        if (live == null) ScheduleRefusalResync();   // the bulk image carries it too
        OnUiThread(() =>
        {
            // A newer change has its own wait and keeps its pending value.
            var pending = _pendingOutputBlock is { } p && Matches(p) ? null : _pendingOutputBlock;
            PublishOutputBlock(live ?? _outputBlock, pending);
        });
        RefreshPinMap(force: true);
        return live is { } now && Matches(now);
    }

    public void FetchOutputBlock()
    {
        if (_device.GetOutputBlock(OutputSwitchSupported) is not { } live) return;
        OnUiThread(() => PublishOutputBlock(live, _pendingOutputBlock));
    }

    /// <summary>The block byte is notified when a change is accepted, with the values
    /// it will bring, so what runs is followed from here.</summary>
    private void ApplyNotifiedOutputBlock(byte raw)
    {
        var block = OutputBlock.FromRaw(raw, NumOutputSlots, OutputSwitchSupported);
        OnUiThread(() =>
        {
            if (block == EventualOutputBlock) return;
            PublishOutputBlock(_outputBlock, block);
            Task.Run(() => AwaitOutputBlock(block.On, block.Count));
        });
    }

    /// <summary>On the UI thread, now when already there, otherwise after a wait-free post.</summary>
    private void OnUiThread(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    /// <summary>Why the device would refuse <paramref name="target"/>, from its claim
    /// list and the stored settings.</summary>
    public IReadOnlyList<OutputStartProblem> OutputStartProblems(OutputBlock target, IReadOnlyList<PinClaim>? claims = null)
    {
        int slots = NumOutputSlots;
        return new OutputStartContext(
            EventualOutputBlock,
            Enumerable.Range(0, slots).Select(s => (byte)GetOutputSlotType(s)).ToArray(),
            Enumerable.Range(0, slots).Select(GetOutputPinValue).ToArray(),
            Enumerable.Range(0, slots).Select(GetOutputPinR).ToArray(),
            claims ?? PinSnapshot.Claims, PinNaming,
            ActiveI2sClockPins.Select(p => (byte)p).ToArray(), I2sInputEnabled,
            OutputLatencyOptions.FirstOrDefault(o => o.Id == OutputLatencyStatus.RequestedId).NotPwm).Problems(target);
    }

    /// <summary><see cref="OutputStartProblems"/> against a fresh claim list, after a
    /// refusal. Off the UI thread.</summary>
    public IReadOnlyList<OutputStartProblem> DescribeOutputRefusal(OutputBlock target)
    {
        var claims = _device.Get(VC.SYS.PIN_CLAIMS, 0, PinClaimsReply.RequestSize, out var data) == LinkStatus.Ok
            ? PinClaimsReply.Decode(data)?.Claims : null;
        return OutputStartProblems(target, claims);
    }
}
