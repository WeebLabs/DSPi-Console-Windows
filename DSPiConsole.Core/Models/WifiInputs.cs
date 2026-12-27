namespace DSPiConsole.Core.Models;

/// <summary>
/// The Wi-Fi inputs as shown in Settings: the Wi-Fi rows of RADIO.WL_SOURCES against
/// the protocols this app knows. Port of the macOS Console's WiFiInputs.
/// </summary>
public sealed class WifiInputs
{
    public sealed record Protocol(int Index, string Name, string Detail);

    private static readonly Protocol[] Catalogue =
    {
        new(WirelessSources.AirPlay, "AirPlay", "Play audio from an iPhone, iPad or Mac on the same network."),
        new(WirelessSources.Vban, "VBAN", "Play audio from Voicemeeter or other VBAN software on the same network."),
    };

    private static Protocol ProtocolFor(int index) =>
        Array.Find(Catalogue, p => p.Index == index)
        ?? new Protocol(index, WirelessSources.Name(index), "A network audio input that this version of DSPi Console does not know yet.");

    public enum Tone { Good, Pending, Warning, Quiet }

    public sealed record ItemStatus(string Word, Tone Tone, string? Detail = null);

    /// <param name="Unavailable">Why this device cannot run it; null when it can.</param>
    /// <param name="Settings">What the switches show: a write still under way, else the device's.</param>
    /// <param name="InUse">The input, or about to be: the firmware refuses turning it off.</param>
    /// <param name="StreamName">VBAN only: the stream name its auto switch takes.</param>
    public sealed record Item(Protocol Protocol, string? Unavailable, byte Settings, WirelessSourceCaps Caps,
        WirelessSourceLive Live, bool WriteQueued, bool InUse, string? StreamName)
    {
        public bool IsAvailable => Unavailable == null;
        public bool Enabled => (Settings & WirelessSources.EnabledBit) != 0;
        public bool AutoSwitch => (Settings & WirelessSources.AutoSwitchBit) != 0;
        public bool HasAutoSwitch => IsAvailable && Caps.HasFlag(WirelessSourceCaps.AutoSwitch);
        public bool Locked => InUse && Enabled;

        public string LockMessage =>
            $"{Protocol.Name} is the selected input. Choose another input source before turning {Protocol.Name} off.";

        /// <summary>What a SET may carry: the settings shown without bits the row does not take.</summary>
        internal byte WritableSettings =>
            (byte)(Settings & (WirelessSources.EnabledBit | (HasAutoSwitch ? WirelessSources.AutoSwitchBit : 0)));

        public bool ShowsStreamName => StreamName != null && IsAvailable && Enabled;

        /// <summary>Auto Switch is on but no name is stored, so it never switches.</summary>
        public bool StreamNameMissing => ShowsStreamName && HasAutoSwitch && AutoSwitch && StreamName!.Length == 0;

        /// <summary>Null while off or unavailable.</summary>
        public ItemStatus? Status
        {
            get
            {
                if (!IsAvailable || !Enabled) return null;
                if (Live.HasFlag(WirelessSourceLive.SessionWaiting))
                    return new("Switching to this input", Tone.Pending, "Audio is waiting to play.");
                if (InUse)
                {
                    string? how = Live.HasFlag(WirelessSourceLive.ReturnArmed) ? "The DSPi switched to this input automatically." : null;
                    return Live.HasFlag(WirelessSourceLive.Playing) ? new("Playing audio", Tone.Good, how)
                        : new("Waiting for audio", Tone.Pending, how ?? "No audio has arrived yet.");
                }
                if (Live.HasFlag(WirelessSourceLive.Reachable)) return new("Ready for audio", Tone.Good);
                if (AutoSwitch) return new("Not available", Tone.Warning, "Other devices cannot reach this input on the network at the moment.");
                return new("Ready when selected", Tone.Quiet, "Other devices can only find this input while it is the selected input.");
            }
        }

        /// <summary>The line under the description: that the switch is held, else what the status adds.</summary>
        public string? Note => !Locked ? Status?.Detail
            : (Status?.Detail is { } d ? d + " " : "") + "To turn this input off, choose another input source first.";
    }

    /// <summary>The protocols this app names, then any other row the device reports.</summary>
    public IReadOnlyList<Item> Items { get; }

    /// <param name="pending">Row settings this app wrote that no read has shown yet.</param>
    /// <param name="vbanName">The stream name to show, null when the device reports none.</param>
    public WifiInputs(WirelessSources? sources, IReadOnlyDictionary<int, byte> pending, int inputSource, string? vbanName)
    {
        var rows = (sources?.Rows ?? Array.Empty<WirelessSourceRow>())
            .Where(r => r.Index != WirelessSources.Bluetooth).ToDictionary(r => r.Index);
        Items = Catalogue.Select(p => p.Index).Union(rows.Keys.Order()).Select(index =>
        {
            var row = rows.GetValueOrDefault(index);
            string? unavailable = !row.IsBuilt ? "Not included in this firmware"
                : !row.Caps.HasFlag(WirelessSourceCaps.Input) ? "Not available on this device" : null;
            bool available = unavailable == null;
            return new Item(ProtocolFor(index), unavailable,
                !available ? (byte)0 : pending.TryGetValue(index, out var wrote) ? wrote : row.InEffect,
                row.Caps, row.Live, row.WriteQueued,
                InUse: available && (row.Live.HasFlag(WirelessSourceLive.IsInput) || WirelessSources.RowOf(inputSource) == index),
                StreamName: available && index == WirelessSources.Vban ? vbanName : null);
        }).ToList();
    }

    /// <summary>Some Wi-Fi protocol can be an input here.</summary>
    public bool IsShown => Items.Any(i => i.IsAvailable);

    /// <summary>Every protocol with an auto switch, off ones included, so one turned on later already agrees.</summary>
    private IEnumerable<Item> AutoSwitchRows => Items.Where(i => i.HasAutoSwitch);

    public bool HasAutoSwitch => AutoSwitchRows.Any();
    /// <summary>One switch covers them all: on only when all are.</summary>
    public bool AutoSwitchOn => HasAutoSwitch && AutoSwitchRows.All(i => i.AutoSwitch);

    /// <summary>What the switch covers, or how the protocols differ.</summary>
    public string AutoSwitchScope
    {
        get
        {
            var on = AutoSwitchRows.Where(i => i.AutoSwitch).Select(i => i.Protocol.Name).ToList();
            var off = AutoSwitchRows.Where(i => !i.AutoSwitch).Select(i => i.Protocol.Name).ToList();
            if (on.Count > 0 && off.Count > 0)
                return $"Now on for {Names(on)}, and off for {Names(off)}. Changing this sets all of them.";
            var all = AutoSwitchRows.Select(i => i.Protocol.Name).ToList();
            return all.Count == 0 ? ""
                : $"Applies to {Names(all)}.";
        }
    }

    private static string Names(List<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.SkipLast(1)) + " and " + names[^1];

    /// <summary>The row writes that turn one protocol on or off; none while it is held or unavailable.</summary>
    public IReadOnlyList<(int Index, byte Settings)> Enable(int index, bool on) =>
        Items.Where(i => i.Protocol.Index == index && i.IsAvailable && i.Enabled != on && (on || !i.Locked))
            .Select(i => (index, With(i.WritableSettings, WirelessSources.EnabledBit, on))).ToList();

    /// <summary>The row writes that bring every auto switch to <paramref name="on"/>.</summary>
    public IReadOnlyList<(int Index, byte Settings)> SetAutoSwitch(bool on) =>
        AutoSwitchRows.Where(i => i.AutoSwitch != on)
            .Select(i => (i.Protocol.Index, With(i.WritableSettings, WirelessSources.AutoSwitchBit, on))).ToList();

    private static byte With(byte bits, byte bit, bool on) => (byte)(on ? bits | bit : bits & ~bit);

    public const string AutoSwitchTitle = "Switch to a Wi-Fi input when it starts playing";
    public const string AutoSwitchCaption =
        "When on, the DSPi switches to a Wi-Fi input when audio starts playing to it, and back when the audio stops. When off, other devices can only find a Wi-Fi input while it is the selected input.";
    public const string StreamNameNote =
        "The DSPi only switches to VBAN automatically for a stream with this name. Once VBAN is the selected input, any stream plays.";
    public const string StreamNameMissingNote = "Automatic switching is on, but no stream name is set, so the DSPi never switches to VBAN by itself.";
    public const string Footer = "Inputs that are turned on here can be chosen as the input source in the main window. These settings can only be changed over USB.";
}

/// <summary>
/// Values this app wrote that no read has shown yet, so a read already under way
/// cannot flip a control back. All but <see cref="Clock"/> on one thread.
/// </summary>
public sealed class PendingWrites<T>
{
    private readonly Dictionary<int, (T Value, int Ticket, int DoneAt)> _entries = new();
    private int _tickets, _clock;

    /// <summary>Take this before a read starts, for <see cref="Reconcile"/>.</summary>
    public int Clock => Volatile.Read(ref _clock);

    public IReadOnlyDictionary<int, T> Values => _entries.ToDictionary(e => e.Key, e => e.Value.Value);

    /// <summary>The write is about to be sent. Returns its ticket for <see cref="Finish"/>.</summary>
    public int Begin(int key, T value)
    {
        _entries[key] = (value, ++_tickets, 0);
        return _tickets;
    }

    /// <summary>The device answered. A refused value is dropped at once, an
    /// accepted one stays until a read that started later; neither touches a
    /// newer write of the same key.</summary>
    public void Finish(int key, int ticket, bool accepted)
    {
        if (!_entries.TryGetValue(key, out var entry) || entry.Ticket != ticket) return;
        if (accepted) _entries[key] = entry with { DoneAt = Interlocked.Increment(ref _clock) };
        else _entries.Remove(key);
    }

    /// <summary>A read that started at <paramref name="clock"/> has arrived.</summary>
    public void Reconcile(int clock)
    {
        foreach (var (key, entry) in _entries.ToList())
            if (entry.DoneAt != 0 && entry.DoneAt <= clock) _entries.Remove(key);
    }

    public void Clear() => _entries.Clear();
}

/// <summary>Sends writes one at a time, in the order they were made, each only
/// to the connection it was made for.</summary>
public sealed class DeviceWriteQueue
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <param name="connection">The connection in use now, null for none.</param>
    /// <param name="send">Runs when its turn comes. It is given a check that is
    /// false once that connection has ended: ask it right before each write.</param>
    public async Task RunAsync(Func<ulong?> connection, Func<Func<bool>, Task> send)
    {
        ulong? made = connection();
        await _turn.WaitAsync();
        try { await send(() => made != null && connection() == made); }
        finally { _turn.Release(); }
    }
}
