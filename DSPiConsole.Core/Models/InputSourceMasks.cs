namespace DSPiConsole.Core.Models;

/// <summary>INPUT.SOURCES: the input sources this board can ever offer, and
/// those an INPUT.SOURCE SET would accept now. Bit n is source n.</summary>
public readonly record struct InputSourceMasks(ushort Valid, ushort Selectable)
{
    public const int ReplyLength = 4;
    public const byte NotifyEvent = 0x16;

    /// <summary>u16 valid, u16 selectable. Selectable is kept within valid, so a
    /// source that cannot exist is never offered. Null on a short reply.</summary>
    public static InputSourceMasks? FromReply(ReadOnlySpan<byte> d)
    {
        if (d.Length < ReplyLength) return null;
        int valid = d[0] | d[1] << 8;
        return new InputSourceMasks((ushort)valid, (ushort)((d[2] | d[3] << 8) & valid));
    }

    /// <summary>NOTIFY_EVT_INPUT_SOURCES: the reply after a 4-byte event header.</summary>
    public static InputSourceMasks? FromNotification(ReadOnlySpan<byte> packet) =>
        packet.Length >= 4 + ReplyLength && packet[0] == 0x02 && packet[1] == NotifyEvent ? FromReply(packet[4..]) : null;

    /// <summary>The masks as the separate input settings give them, for when
    /// INPUT.SOURCES could not be read.</summary>
    /// <param name="spdifInputs">How many the device has, and in <paramref name="spdifOn"/> how many are on.</param>
    /// <param name="i2sOn">Null when the device has no such input; <paramref name="adatOn"/> likewise.</param>
    public static InputSourceMasks FromSettings(int spdifInputs, int spdifOn, bool? i2sOn, bool? adatOn, WirelessSources? wireless)
    {
        int valid = 0, selectable = 0;
        void Add(int source, bool on)
        {
            valid |= 1 << source;
            if (on) selectable |= 1 << source;
        }
        Add(0, true);   // USB
        for (int i = 0; i < spdifInputs; i++) Add(i == 0 ? 1 : 3 + i, i < spdifOn);   // 1, then 4 to 6
        if (i2sOn is { } i2s) Add(2, i2s);
        if (adatOn is { } adat) Add(3, adat);
        foreach (int index in new[] { WirelessSources.Bluetooth, WirelessSources.AirPlay, WirelessSources.Vban })
            if (wireless?.Built(index) is { } row && row.Caps.HasFlag(WirelessSourceCaps.Input))
                Add(WirelessSources.InputSourceOf(index), row.Enabled);
        return new InputSourceMasks((ushort)valid, (ushort)selectable);
    }

    public bool Exists(int source) => Has(Valid, source);
    public bool IsSelectable(int source) => Has(Selectable, source);

    private static bool Has(ushort mask, int source) => source is >= 0 and < 16 && (mask >> source & 1) != 0;
}
