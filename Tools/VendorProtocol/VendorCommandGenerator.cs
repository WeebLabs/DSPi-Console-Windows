using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DSPiConsole.Tools.VendorProtocol;

/// <summary>
/// Turns the firmware's dspi_commands.json into VendorCommands.g.cs. Shared by the
/// generator tool (Program.cs) and VendorCommandsTests, which fails when the committed
/// file and a fresh generation differ. Throws on anything it does not recognise, so a
/// registry change that needs new code is noticed rather than guessed at.
/// </summary>
public static class VendorCommandGenerator
{
    private static readonly Dictionary<string, string> AddressKinds = new()
    {
        ["NONE"] = "None",
        ["CHANNEL"] = "Channel",
        ["INPUT"] = "Input",
        ["OUTPUT"] = "Output",
        ["OUTPUT_ALL"] = "OutputAll",
        ["SLOT"] = "Slot",
        ["PIN_OUTPUT"] = "PinOutput",
        ["PRESET"] = "Preset",
        ["CH_BAND"] = "ChannelBand",
        ["IN_OUT"] = "InputOutput",
        ["SOURCE"] = "Source",
        ["SPDIF_RX"] = "SpdifRx",
        ["I2S_PAIR"] = "I2SPair",
        ["ROLE"] = "Role",
        ["CS_SLOT"] = "CsSlot",
        ["CS_SLOT_TYPE"] = "CsSlotType",
        ["CS_SUB"] = "CsSub",
        ["CS_GROUP"] = "CsGroup",
        ["CS_MACRO"] = "CsMacro",
        ["CS_MACRO_STEP"] = "CsMacroStep",
        ["CS_PAGE"] = "CsPage",
        ["CS_NOUN"] = "CsNoun",
        ["PAGE"] = "Page",
        ["PAGE_CMD"] = "PageCommand",
        ["OFFSET"] = "Offset",
        ["INDEX"] = "Index",
    };

    // Registry spelling to enum member, in the firmware's bit order.
    private static readonly (string Registry, string Member)[] Flags =
    [
        ("USB_ONLY", "UsbOnly"),
        ("SET_USB_ONLY", "SetUsbOnly"),
        ("BULK", "Bulk"),
        ("DEFERRED", "Deferred"),
        ("FLASH", "Flash"),
        ("RESTART", "Restart"),
        ("KEEPALIVE", "Keepalive"),
        ("WIRED_ONLY", "WiredOnly"),
    ];

    public static string Generate(string registryJson)
    {
        using var doc = JsonDocument.Parse(registryJson);
        var root = doc.RootElement;
        var protocol = root.GetProperty("protocol");
        int major = protocol.GetProperty("major").GetInt32();
        int minor = protocol.GetProperty("minor").GetInt32();

        var pages = new List<Page>();
        var seenIds = new HashSet<int>();
        foreach (var p in root.GetProperty("pages").EnumerateArray())
        {
            var page = new Page(
                p.GetProperty("page").GetInt32(),
                p.GetProperty("mnemonic").GetString()!,
                p.GetProperty("revision").GetInt32(),
                OptionalString(p, "doc"),
                []);
            if (page.Number is < 1 or > 0xFF) throw Bad($"page {page.Number} out of range");
            RequireIdentifier(page.Name, "page mnemonic");

            foreach (var c in p.GetProperty("commands").EnumerateArray())
            {
                var cmd = ReadCommand(page, c);
                if (!seenIds.Add(cmd.Id)) throw Bad($"duplicate ID 0x{cmd.Id:X4}");
                page.Commands.Add(cmd);
            }
            pages.Add(page);
        }

        return Emit(major, minor, pages);
    }

    private static Command ReadCommand(Page page, JsonElement c)
    {
        string name = c.GetProperty("name").GetString()!;
        RequireIdentifier(name, "command name");
        if (name == page.Name) throw Bad($"{name}: a command may not share its page's name");

        int number = c.GetProperty("cmd").GetInt32();
        int id = c.GetProperty("id").GetInt32();
        if (number is < 0x10 or > 0xFF) throw Bad($"{page.Name}.{name}: command number 0x{number:X2} out of range");
        if (id != ((page.Number << 8) | number)) throw Bad($"{page.Name}.{name}: ID 0x{id:X4} is not (page << 8) | cmd");

        bool hasGet = c.GetProperty("get").GetBoolean();
        bool hasSet = c.GetProperty("set").GetBoolean();
        if (!hasGet && !hasSet) throw Bad($"{page.Name}.{name}: neither GET nor SET");

        string addrToken = c.GetProperty("addr").GetString()!;
        if (!AddressKinds.TryGetValue(addrToken, out var addr)) throw Bad($"{page.Name}.{name}: unknown address kind {addrToken}");

        var getLenElement = c.GetProperty("get_len");
        string getLength;
        if (!hasGet)
        {
            if (getLenElement.ValueKind != JsonValueKind.Null) throw Bad($"{page.Name}.{name}: get_len without a GET");
            getLength = "VendorReplyLength.None";
        }
        else if (getLenElement.ValueKind == JsonValueKind.Number)
        {
            getLength = $"VendorReplyLength.Fixed({getLenElement.GetInt32()})";
        }
        else if (getLenElement.ValueKind == JsonValueKind.String && getLenElement.GetString() == "var")
        {
            getLength = "VendorReplyLength.Variable";
        }
        else
        {
            throw Bad($"{page.Name}.{name}: GET with get_len {getLenElement}");
        }

        int setMin = c.GetProperty("set_min").GetInt32();
        int setMax = c.GetProperty("set_max").GetInt32();
        if (setMin < 0 || setMax < setMin) throw Bad($"{page.Name}.{name}: bad SET bounds {setMin}..{setMax}");
        if (!hasSet && (setMin != 0 || setMax != 0)) throw Bad($"{page.Name}.{name}: SET bounds without a SET");

        var flagMembers = new List<string>();
        var tokens = c.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!).ToHashSet();
        foreach (var (registry, member) in Flags)
            if (tokens.Remove(registry)) flagMembers.Add("VendorCommandFlags." + member);
        if (tokens.Count > 0) throw Bad($"{page.Name}.{name}: unknown flags {string.Join(", ", tokens)}");

        var buildElement = c.GetProperty("build");
        string? build = buildElement.ValueKind == JsonValueKind.Null ? null : buildElement.GetString();

        return new Command(id, name, hasGet, hasSet, addr, getLength, setMin, setMax,
            flagMembers.Count == 0 ? "VendorCommandFlags.None" : string.Join(" | ", flagMembers),
            build, OptionalString(c, "doc"));
    }

    private static string Emit(int major, int minor, List<Page> pages)
    {
        var sb = new StringBuilder();
        void L(string line = "") => sb.Append(line).Append('\n');

        L("// <auto-generated>");
        L("// GENERATED by Tools/VendorProtocol from DSPiConsole.Usb/Protocol/dspi_commands.json.");
        L("// Do not edit: update the registry and run the generator again");
        L("// (dotnet run --project Tools/VendorProtocol). VendorCommandsTests fails when the");
        L("// two disagree.");
        L("// </auto-generated>");
        L();
        L("namespace DSPiConsole.Usb.Protocol;");
        L();
        L("/// <summary>");
        L("/// Paged protocol version this registry describes. The probe accepts a device whose");
        L("/// SYS.PROTOCOL_INFO major equals <see cref=\"Major\"/>.");
        L("/// </summary>");
        L("public static class VendorProtocolVersion");
        L("{");
        L($"    public const byte Major = {major};");
        L($"    public const byte Minor = {minor};");
        L("}");
        L();
        L("/// <summary>Every command, as <c>VC.PAGE.NAME</c>.</summary>");
        L("public static class VC");
        L("{");
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (i > 0) L();
            if (page.Doc is not null) L($"    /// <summary>{Xml(page.Doc)}.</summary>");
            L($"    public static class {page.Name}");
            L("    {");
            L($"        public const byte Page = 0x{page.Number:X2};");
            L($"        public const int Revision = {page.Revision};");
            foreach (var c in page.Commands)
            {
                string dirs = c.HasGet && c.HasSet ? "GET and SET" : c.HasGet ? "GET" : "SET";
                string summary = c.Doc is null ? dirs + "." : $"{Xml(TrimPeriod(c.Doc))}. {dirs}.";
                if (c.Build is not null) summary += $" Build: <c>{Xml(c.Build)}</c>.";
                L($"        /// <summary>{summary}</summary>");
                L($"        public static readonly VendorCommand {c.Name} = new(0x{c.Id:X4});");
            }
            L("    }");
        }
        L("}");
        L();
        L("public static partial class VendorCommandRegistry");
        L("{");
        L("    /// <summary>Every page, in registry order.</summary>");
        L("    public static IReadOnlyList<VendorPageInfo> Pages { get; } =");
        L("    [");
        foreach (var page in pages)
            L($"        new(0x{page.Number:X2}, \"{page.Name}\", {page.Revision}),");
        L("    ];");
        L();
        L("    /// <summary>Every command, in registry order.</summary>");
        L("    public static IReadOnlyList<VendorCommandInfo> All { get; } =");
        L("    [");
        foreach (var page in pages)
            foreach (var c in page.Commands)
            {
                string build = c.Build is null ? "null" : Literal(c.Build);
                L($"        new(VC.{page.Name}.{c.Name}, \"{page.Name}\", \"{c.Name}\", " +
                  $"{Bool(c.HasGet)}, {Bool(c.HasSet)}, VendorAddressKind.{c.Address}, " +
                  $"{c.GetLength}, {c.SetMin}, {c.SetMax}, {c.Flags}, {build}),");
            }
        L("    ];");
        L("}");
        return sb.ToString();
    }

    private static string? OptionalString(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0
            ? v.GetString()
            : null;

    private static void RequireIdentifier(string s, string what)
    {
        if (s.Length == 0 || !(char.IsAsciiLetter(s[0]) || s[0] == '_') || !s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            throw Bad($"{what} '{s}' is not a C# identifier");
    }

    private static string TrimPeriod(string s) => s.TrimEnd().TrimEnd('.');
    private static string Bool(bool b) => b ? "true" : "false";
    private static string Xml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Literal(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
            sb.Append(ch switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                _ when ch < ' ' => "\\u" + ((int)ch).ToString("X4", CultureInfo.InvariantCulture),
                _ => ch.ToString(),
            });
        return sb.Append('"').ToString();
    }

    private static InvalidDataException Bad(string message) => new("dspi_commands.json: " + message);

    private sealed record Page(int Number, string Name, int Revision, string? Doc, List<Command> Commands);

    private sealed record Command(
        int Id, string Name, bool HasGet, bool HasSet, string Address, string GetLength,
        int SetMin, int SetMax, string Flags, string? Build, string? Doc);
}
