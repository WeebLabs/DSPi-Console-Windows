namespace DSPiConsole.Core.Models;

/// <summary>
/// Pure formatting and selectability helpers for input sources, shared between
/// the WinUI view model and Core unit tests.
/// </summary>
public static class InputSourceFormatting
{
    public const byte AdatInputPinUnset = 0xFF;

    private const int SourceUsb = 0;
    private const int SourceSpdif = 1;
    private const int SourceI2s = 2;
    private const int SourceAdat = 3;
    private const int SourceSpdif2 = 4;
    private const int SourceSpdif3 = 5;
    private const int SourceSpdif4 = 6;

    /// <summary>Detail text for the ADAT input row in Source Names.</summary>
    public static string AdatDetail(byte adatInputPin) =>
        adatInputPin == AdatInputPinUnset
            ? "Lightpipe, no pin assigned"
            : $"Lightpipe on GPIO {adatInputPin}";

    /// <summary>Detail text for an S/PDIF input row in Source Names.</summary>
    public static string SpdifDetail(byte pin) =>
        pin != 0 ? $"Receiver on GPIO {pin}" : "S/PDIF receiver";

    /// <summary>Whether the device would accept <paramref name="source"/> now: its
    /// input block is switched on and, for S/PDIF, within the block count (or
    /// for ADAT, has an assigned pin).</summary>
    public static bool IsSelectable(
        int source,
        bool spdifEnabled,
        int spdifCount,
        bool i2sSupported,
        bool i2sEnabled,
        bool adatSupported,
        bool adatEnabled,
        byte adatPin)
    {
        switch (source)
        {
            case SourceUsb:
                return true;
            case SourceI2s:
                return i2sSupported && i2sEnabled;
            case SourceAdat:
                return adatSupported && adatEnabled && adatPin != AdatInputPinUnset;
            default:
                int idx = source switch
                {
                    SourceSpdif => 0,
                    SourceSpdif2 => 1,
                    SourceSpdif3 => 2,
                    SourceSpdif4 => 3,
                    _ => -1,
                };
                return idx >= 0 && spdifEnabled && idx < spdifCount;
        }
    }
}
