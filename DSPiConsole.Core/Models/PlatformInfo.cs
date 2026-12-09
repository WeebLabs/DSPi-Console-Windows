namespace DSPiConsole.Core.Models;

public enum PlatformType : byte
{
    RP2040 = 0,
    RP2350 = 1
}

public class PlatformInfo
{
    public PlatformType Platform { get; }
    public int OutputCount { get; }
    public string Name { get; }
    public int TotalChannelCount => 2 + OutputCount;

    private PlatformInfo(PlatformType platform, int outputCount, string name)
    {
        Platform = platform;
        OutputCount = outputCount;
        Name = name;
    }

    public static PlatformInfo ForPlatform(PlatformType platform) => platform switch
    {
        // Output channels (firmware 1.1.7, no PDM): 4 on RP2040, 8 on RP2350.
        PlatformType.RP2040 => new PlatformInfo(PlatformType.RP2040, 4, "RP2040"),
        PlatformType.RP2350 => new PlatformInfo(PlatformType.RP2350, 8, "RP2350"),
        _ => new PlatformInfo(PlatformType.RP2040, 4, "RP2040") // default
    };

    /// <summary>
    /// Default platform used when device is not connected.
    /// </summary>
    public static PlatformInfo Default => ForPlatform(PlatformType.RP2040);
}
