using DSPiConsole.Core.Models;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Control Surfaces automations (caps v28). Automation n is macro n, which holds the
/// actions, plus trigger n, which says what starts them and what must be true. Both
/// are read and written with the rest of the config
/// (<see cref="SetCsMacro"/>); this is their live state and the Automatic Runs
/// switch.
/// </summary>
public partial class MainViewModel
{
    private CsAutoTrigger[] _csTriggers = NewEmptyTriggers();
    private CsAutoStatusPacket? _csAutoStatus;
    private readonly DSPiConsole.Core.InFlightGate _csAutoEventGate = new();
    private volatile bool _csAutoEventAgain;

    /// <summary>Automations can start by themselves. Before, they are run by hand.</summary>
    public bool CsAutomationsSupported => _csCaps?.HasAutomations == true;

    public IReadOnlyList<CsAutoTrigger> CsTriggers => _csTriggers;

    /// <summary>The switch, what waits to run, and how often each one ran. Null when
    /// the device has not said.</summary>
    public CsAutoStatusPacket? CsAutoStatus => _csAutoStatus;

    private static CsAutoTrigger[] NewEmptyTriggers()
    {
        var a = new CsAutoTrigger[CsLimits.MaxMacros];
        for (int i = 0; i < a.Length; i++) a[i] = new CsAutoTrigger();
        return a;
    }

    private void HookCsAutomationNotifications() =>
        _device.CsAutomationNotified += (_, _) => Task.Run(() =>
        {
            // A burst of these needs one read after the last of them, not one each.
            _csAutoEventAgain = true;
            while (_csAutoEventAgain && _csAutoEventGate.TryEnter())
            {
                try
                {
                    _csAutoEventAgain = false;
                    RefreshCsAutoStatus();
                    RefreshCsExtStatus();
                }
                finally { _csAutoEventGate.Exit(); }
            }
        });

    /// <summary>Re-read the live state. False if the device didn't answer. Blocking;
    /// call off the UI thread.</summary>
    public bool RefreshCsAutoStatus()
    {
        if (!CsAutomationsSupported || !IsDeviceConnected || _device.GetCsAutoStatus() is not { } read) return false;
        _csAutoStatus = read;
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(CsAutoStatus)));
        return true;
    }

    /// <summary>Move the Automatic Runs switch. On also lets the automations the
    /// device stopped for running too often start again. False when it would not.
    /// Blocking; call off the UI thread.</summary>
    public bool SetCsAutoArmed(bool on)
    {
        lock (_csWriteLock)
        {
            if (!CsConfigRead) return false;
            using var edit = BeginControlsEdit();
            bool done = _device.SetCsAutoArmed(on, clearTrips: on);
            RefreshCsAutoStatus();
            return done;
        }
    }

    /// <summary>What the device reports wrong with an automation it holds, or null.</summary>
    public byte? CsAutomationFault(int idx) =>
        CsAutomationText.Fault(idx, _csMacros[idx], _csTriggers[idx], _csExtStatus, _csAutoStatus);
}
