using System.Text;
using DSPiConsole.Core.Link;

namespace DSPiConsole.Core.Models;

/// <summary>What a wireless source's row says the source can do.</summary>
[Flags]
public enum WirelessSourceCaps : byte
{
    None = 0,
    Built = 0x01,
    AutoSwitch = 0x02,
    /// <summary>It has Discoverable and Connectable switches.</summary>
    ScanModes = 0x04,
    Input = 0x08,
}

[Flags]
public enum WirelessSourceLive : byte
{
    None = 0,
    IsInput = 0x01,
    Reachable = 0x02,
    Playing = 0x04,
    /// <summary>It took the input by itself, and the previous input comes back when it ends.</summary>
    ReturnArmed = 0x08,
    /// <summary>A session waits for the input switch to it.</summary>
    SessionWaiting = 0x10,
}

/// <summary>One wireless source of RADIO.WL_SOURCES.</summary>
/// <param name="InEffect">Its settings bits: the queued ones while a write
/// waits, else the stored ones. What the controls show.</param>
/// <param name="WriteQueued">A write of this row's own settings is not yet in flash.</param>
public readonly record struct WirelessSourceRow(
    int Index, byte InEffect, byte Stored, WirelessSourceCaps Caps, WirelessSourceLive Live, bool WriteQueued = false)
{
    public bool IsBuilt => Caps.HasFlag(WirelessSourceCaps.Built);
    public bool Enabled => (InEffect & WirelessSources.EnabledBit) != 0;
    public bool AutoSwitch => (InEffect & WirelessSources.AutoSwitchBit) != 0;

    /// <summary>The bits a SET to this row may carry; the device refuses any
    /// other. Those it already holds are its own, so it takes them back.</summary>
    public byte WritableBits => (byte)(WirelessSources.EnabledBit
        | (Caps.HasFlag(WirelessSourceCaps.AutoSwitch) ? WirelessSources.AutoSwitchBit : 0)
        | (Caps.HasFlag(WirelessSourceCaps.ScanModes) ? WirelessSources.DiscoverableBit | WirelessSources.ConnectableBit : 0)
        | InEffect);
}

/// <summary>
/// RADIO.WL_SOURCES: one row per wireless audio source (Bluetooth, AirPlay,
/// VBAN), with its switches and live state. Layout: firmware
/// wireless_sources_spec.md. Port of the macOS Console's WirelessSources.
/// </summary>
public sealed class WirelessSources
{
    public const int Bluetooth = 0, AirPlay = 1, Vban = 2;

    /// <summary>Settings bits, the same in a row and in a SET.</summary>
    public const byte EnabledBit = 0x01, DiscoverableBit = 0x02, ConnectableBit = 0x04, AutoSwitchBit = 0x08;

    private const int HeaderSize = 4, RowSize = 4;
    /// <summary>What a GET asks for: room for eight rows, so a later firmware's
    /// extra ones arrive.</summary>
    public const int ReplyLength = HeaderSize + 8 * RowSize;

    /// <summary>Some radio settings write is queued, not necessarily one of these rows.</summary>
    public bool RadioWriteQueued { get; init; }
    public IReadOnlyList<WirelessSourceRow> Rows { get; init; } = Array.Empty<WirelessSourceRow>();

    /// <summary>The row of a source this firmware was built with, else null.</summary>
    public WirelessSourceRow? Built(int index)
    {
        foreach (var row in Rows)
            if (row.Index == index && row.IsBuilt) return row;
        return null;
    }

    /// <summary>The row count and size come from the header, so a firmware with
    /// more or longer rows still reads; a reply too short for a row ends the
    /// list there.</summary>
    public static WirelessSources? FromReply(ReadOnlySpan<byte> d)
    {
        if (d.Length < HeaderSize || d[1] < RowSize) return null;
        var rows = new List<WirelessSourceRow>();
        for (int i = 0; i < d[0]; i++)
        {
            int at = HeaderSize + i * d[1];
            if (at + RowSize > d.Length) break;
            rows.Add(new WirelessSourceRow(i, d[at], d[at + 1], (WirelessSourceCaps)d[at + 2], (WirelessSourceLive)d[at + 3],
                                           i < 8 && (d[3] & (1 << i)) != 0));
        }
        return new WirelessSources { RadioWriteQueued = (d[2] & 0x01) != 0, Rows = rows };
    }

    public static byte[] SetPayload(int index, byte settings) => new[] { (byte)index, settings };

    public static string Name(int index) => index switch
    {
        Bluetooth => "Bluetooth",
        AirPlay => "AirPlay",
        Vban => "VBAN",
        _ => $"Wireless source {index}",
    };

    /// <summary>INPUT.SOURCE values run on from Bluetooth's 7 in row order.</summary>
    public static int InputSourceOf(int index) => Models.Bluetooth.InputSource + index;

    /// <summary>The row behind an input source, or null for a wired one.</summary>
    public static int? RowOf(int inputSource) =>
        inputSource - Models.Bluetooth.InputSource is >= Bluetooth and <= Vban and var row ? row : null;

    private static string SettingsPage(int index) =>
        index == Bluetooth ? "Settings > Connectivity > Bluetooth" : "Settings > Connectivity > Wi-Fi Inputs";

    /// <summary>Shown when the device refuses a source because its input is off.</summary>
    public static string SourceOffMessage(int index) =>
        $"The {Name(index)} input is turned off. Turn it on in {SettingsPage(index)}.";

    /// <summary>Why a document's wireless source cannot be selected here; null
    /// for a wired source.</summary>
    public static string? SourceSkip(int inputSource, bool exists) => RowOf(inputSource) is not { } index ? null
        : exists ? $"Input source {Name(index)} (the {Name(index)} input is turned off; turn it on in {SettingsPage(index)})"
        : $"Input source {Name(index)} (this device has no {Name(index)} input)";

    /// <summary>The refusals the firmware documents for a row's SET, in words;
    /// null for any other status.</summary>
    public static string? RefusalText(LinkStatus status, int index, bool turningOff) => status switch
    {
        LinkStatus.VcState when turningOff =>
            $"{Name(index)} is the selected input. Choose another input source before turning this one off.",
        LinkStatus.VcUnsupported => $"This device's firmware does not include the {Name(index)} input.",
        LinkStatus.VcValue => $"This device's firmware does not accept that setting for the {Name(index)} input.",
        _ => null,
    };
}

/// <summary>RADIO.VBAN_NAME: the one stream name VBAN's auto switch takes;
/// empty is no name.</summary>
/// <param name="InEffect">The queued name while a write waits, else the stored one.</param>
public sealed record VbanStreamName(string InEffect, string Stored, bool WriteQueued)
{
    public const int ReplyLength = 34;
    /// <summary>VBAN's stream name field.</summary>
    public const int MaxLength = 16;

    /// <summary>u8 flags (1 write queued), u8 0, char[16] in effect, char[16] stored.</summary>
    public static VbanStreamName? FromReply(ReadOnlySpan<byte> d) => d.Length < ReplyLength ? null
        : new VbanStreamName(Decode(d.Slice(2, MaxLength)), Decode(d.Slice(2 + MaxLength, MaxLength)), (d[0] & 0x01) != 0);

    /// <summary>Up to the first NUL. A byte the field could not hold reads as
    /// "?", so the name still shows.</summary>
    internal static string Decode(ReadOnlySpan<byte> field)
    {
        var name = new StringBuilder();
        foreach (byte b in field)
        {
            if (b == 0) break;
            name.Append(b is >= 0x20 and < 0x7F ? (char)b : '?');
        }
        return name.ToString();
    }

    /// <summary>What the field accepts: printable ASCII, at most 16 characters.</summary>
    public static string Sanitize(string name) =>
        new(name.Where(c => c is >= ' ' and < (char)0x7F).Take(MaxLength).ToArray());

    /// <summary>The name a person typed. The device compares names byte for
    /// byte, so a space around one would keep it from ever matching.</summary>
    public static string Typed(string text) => Sanitize(text).Trim(' ');

    /// <summary>The name's bytes, or one NUL for no name (the SET takes 1 to 16 bytes).</summary>
    public static byte[] SetPayload(string name) =>
        Sanitize(name) is { Length: > 0 } clean ? Encoding.ASCII.GetBytes(clean) : new byte[] { 0 };
}
