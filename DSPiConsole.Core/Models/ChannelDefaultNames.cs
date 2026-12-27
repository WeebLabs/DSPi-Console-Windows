using System.Linq;

namespace DSPiConsole.Core.Models;

/// <summary>
/// The channel names the device gives a channel nobody named
/// (firmware get_default_channel_name). The device renames such a channel when
/// the input source or its output type changes. A name that differs from its
/// default in one letter counts as the user's own and stops following, so a
/// reset has to write exactly these.
/// </summary>
public static class ChannelDefaultNames
{
    /// <summary>The name of input <paramref name="index"/> (0-based) while the
    /// source with this wire value plays.</summary>
    public static string Input(int index, byte source)
    {
        string side = index % 2 == 0 ? "L" : "R";
        return source switch
        {
            1 => $"SPDIF {side}",
            2 => $"I2S {index / 2 + 1} {side}",
            3 => $"ADAT {index + 1}",
            4 or 5 or 6 => $"SPDIF {source - 2} {side}",
            7 => $"BT {side}",
            8 => $"AirPlay {side}",
            9 => $"VBAN {side}",
            _ => $"USB {index + 1}",
        };
    }

    /// <summary>The name of output <paramref name="index"/> (0-based) on a slot
    /// of this type (0 S/PDIF, 1 I2S, 2 PWM).</summary>
    public static string Output(int index, byte type) =>
        $"{type switch { 1 => "I2S", 2 => "PWM", _ => "SPDIF" }} {index / 2 + 1} {(index % 2 == 0 ? "L" : "R")}";

    /// <summary>Whether this is a name the device itself gives input <paramref name="index"/>.</summary>
    public static bool IsInputDefault(int index, string name) =>
        Enumerable.Range(0, 10).Any(source => Input(index, (byte)source) == name);

    /// <summary>Whether this is a name the device itself gives output <paramref name="index"/>.</summary>
    public static bool IsOutputDefault(int index, string name) =>
        Enumerable.Range(0, 3).Any(type => Output(index, (byte)type) == name);
}
