using System.Text.Json;
using System.Text.Json.Serialization;

namespace DSPiConsole.Core.Link;

/// <summary>What a session is allowed to do (spec 6.3), least to most
/// privileged. Roles are cumulative. The wire spellings are lower case.</summary>
[JsonConverter(typeof(LinkRoleConverter))]
public enum LinkRole
{
    /// <summary>Read-direction commands, poll subscriptions, notifications.</summary>
    [JsonStringEnumMemberName("viewer")] Viewer,
    /// <summary>A viewer's rights plus control SETs (EQ, routing, volumes,
    /// presets, DSP features).</summary>
    [JsonStringEnumMemberName("control")] Control,
    /// <summary>Everything, including config (pins, input sources, device-level
    /// flash config, firmware install, hub and client management).</summary>
    [JsonStringEnumMemberName("admin")] Admin,
}

/// <summary>How much authority a command needs (spec 6.3).</summary>
[JsonConverter(typeof(LinkStrictEnumConverter<LinkCommandClass>))]
public enum LinkCommandClass
{
    /// <summary>Returns state and mutates nothing. A write-as-read command
    /// (a GET transfer that changes the device) is never read.</summary>
    [JsonStringEnumMemberName("read")] Read,
    /// <summary>Changes listening state or runs a transient tool.</summary>
    [JsonStringEnumMemberName("control")] Control,
    /// <summary>Changes board wiring, persistence mode or device-level flash
    /// config, or takes the device away. Admin only.</summary>
    [JsonStringEnumMemberName("config")] Config,
}

public static class LinkRoleExtensions
{
    /// <summary>A value outside the three roles permits nothing.</summary>
    public static bool Permits(this LinkRole role, LinkCommandClass commandClass) => role switch
    {
        LinkRole.Viewer => commandClass == LinkCommandClass.Read,
        LinkRole.Control => commandClass is LinkCommandClass.Read or LinkCommandClass.Control,
        LinkRole.Admin => commandClass is LinkCommandClass.Read or LinkCommandClass.Control or LinkCommandClass.Config,
        _ => false,
    };

    public static string WireName(this LinkRole role) => role switch
    {
        LinkRole.Viewer => "viewer",
        LinkRole.Control => "control",
        LinkRole.Admin => "admin",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Not a Link role."),
    };
}

/// <summary>One row of the command table: a paged command (spec 1.3, 9.3).</summary>
public sealed record LinkCommandEntry
{
    /// <summary>The command ID, <c>(page &lt;&lt; 8) | command</c>.</summary>
    [JsonPropertyName("id")] public required ushort Id { get; init; }
    /// <summary>The firmware's <c>PAGE.NAME</c>, for logs and UI.</summary>
    [JsonPropertyName("name")] public required string Name { get; init; }
    /// <summary>The class of each direction the command has, keyed "get" /
    /// "set". A direction it does not name is not the command's, and is config.
    /// Kept as wire strings so an unknown direction is ignored, not a failure.</summary>
    [JsonPropertyName("classes")] public required IReadOnlyDictionary<string, LinkCommandClass> Classes { get; init; }
    [JsonPropertyName("note")] public string? Note { get; init; }

    public bool Has(LinkDirection direction) => Classes.ContainsKey(LinkPolicy.WireName(direction));

    /// <summary>The direction's class; config for a direction the command lacks.</summary>
    public LinkCommandClass ClassFor(LinkDirection direction) =>
        Classes.TryGetValue(LinkPolicy.WireName(direction), out var c) ? c : LinkCommandClass.Config;
}

/// <summary>
/// The hub's command authorization table: every paged command ID of firmware
/// 1.1.7 with the class of each direction it has, which decides which roles may
/// issue it. The table is dspi-link's policy/commands.json, embedded as a
/// resource so it is never hand-transcribed (spec 9.3). The ID comes from the
/// CMD frame as <c>(wIndex &amp; 0xFF00) | bRequest</c> (spec 6.3, 8.2), never
/// from bRequest alone. Rule 7 of spec section 10: an unlisted ID, or a
/// direction the command does not have, is config, admin only, so a new firmware
/// command stays locked down until somebody classifies it.
/// </summary>
public sealed class LinkPolicy
{
    private const string ResourceName = "DSPiConsole.Core.Link.commands.json";

    private readonly Dictionary<ushort, LinkCommandEntry> _byId;

    /// <summary>Spec version the table was taken from.</summary>
    public string SpecVersion { get; }
    public string Generated { get; }
    public IReadOnlyList<LinkCommandEntry> Entries { get; }

    private sealed record Document(
        [property: JsonPropertyName("spec_version")] string SpecVersion,
        [property: JsonPropertyName("generated")] string Generated,
        [property: JsonPropertyName("commands")] IReadOnlyList<LinkCommandEntry> Commands);

    private LinkPolicy(string specVersion, string generated, IReadOnlyList<LinkCommandEntry> entries)
    {
        SpecVersion = specVersion;
        Generated = generated;
        Entries = entries;
        _byId = new Dictionary<ushort, LinkCommandEntry>();
        foreach (var e in entries) _byId.TryAdd(e.Id, e);
    }

    /// <summary>Parses a table. Throws <see cref="JsonException"/> when it is
    /// malformed, a field is missing or null, or an ID appears twice (which
    /// would make classification and the denied list disagree).</summary>
    public static LinkPolicy Parse(ReadOnlySpan<byte> json)
    {
        var doc = JsonSerializer.Deserialize<Document>(json, LinkJson.Options)
                  ?? throw new JsonException("Empty command table.");
        var seen = new HashSet<ushort>();
        foreach (var entry in doc.Commands)
            if (!seen.Add(entry.Id)) throw new JsonException($"The command table lists 0x{entry.Id:X4} twice.");
        return new LinkPolicy(doc.SpecVersion, doc.Generated, doc.Commands);
    }

    /// <summary>An empty table: every command is config, admin only. The
    /// fallback when the embedded table is missing, so a hub never permits all.</summary>
    public static LinkPolicy Empty { get; } = new("0", "", Array.Empty<LinkCommandEntry>());

    private static readonly Lazy<LinkPolicy?> EmbeddedTable = new(LoadEmbedded);

    /// <summary>The table built into this assembly, or null when it is missing
    /// or malformed. A hub that has no table must refuse to forward anything.</summary>
    public static LinkPolicy? Embedded => EmbeddedTable.Value;

    private static LinkPolicy? LoadEmbedded()
    {
        try
        {
            using var stream = typeof(LinkPolicy).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null) return null;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return Parse(buffer.ToArray());
        }
        catch (Exception)
        {
            // Whatever is wrong with it, a hub without a table forwards nothing.
            return null;
        }
    }

    public LinkCommandEntry? Entry(ushort id) => _byId.GetValueOrDefault(id);

    /// <summary>Fails safe: an unlisted ID, or a direction a listed command does
    /// not have, is config and so admin only.</summary>
    public LinkCommandClass Classify(ushort id, LinkDirection direction) =>
        _byId.TryGetValue(id, out var entry) ? entry.ClassFor(direction) : LinkCommandClass.Config;

    public bool IsAllowed(LinkRole role, ushort id, LinkDirection direction) =>
        role.Permits(Classify(id, direction));

    /// <summary>WireHeader.flags of a bulk write, and its bit 0: apply the
    /// device part too (output routing, wiring, input).</summary>
    private const int BulkFlagsOffset = 12;
    private const byte BulkFlagDevice = 0x01;

    /// <summary>The class of a whole request: its command's, except that a bulk
    /// write asking for the device part is config (spec 6.3), as it carries the
    /// same settings as the config SETs. The flags are in the frame that covers
    /// byte 12 of the blob, so of a chunked write only that chunk is judged.</summary>
    public LinkCommandClass Classify(LinkCmdRequest request)
    {
        if (request.Direction == LinkDirection.Set)
        {
            int offset = request.CommandId switch
            {
                LinkCommandIds.StoreAllParams => BulkFlagsOffset,
                LinkCommandIds.StoreAllParamsChunk => BulkFlagsOffset - request.WValue,
                _ => -1,
            };
            var payload = request.Payload;
            if (offset >= 0 && offset < payload.Length && (payload[offset] & BulkFlagDevice) != 0)
                return LinkCommandClass.Config;
        }
        return Classify(request.CommandId, request.Direction);
    }

    public bool IsAllowed(LinkRole role, LinkCmdRequest request) => role.Permits(Classify(request));

    /// <summary>Every (ID, direction) in the table this role may not use, for the
    /// auth reply's policy.denied_ids (spec 6.3, 7.3), so clients can grey out
    /// controls without replicating the classification. Unlisted IDs are not
    /// listed: they are already denied by the fail-safe rule.</summary>
    public IReadOnlyList<(ushort Id, LinkDirection Direction)> Denied(LinkRole role)
    {
        var denied = new List<(ushort, LinkDirection)>();
        foreach (var entry in Entries.OrderBy(e => e.Id))
            foreach (var d in new[] { LinkDirection.Set, LinkDirection.Get })
                if (entry.Has(d) && !role.Permits(entry.ClassFor(d))) denied.Add((entry.Id, d));
        return denied;
    }

    public static string WireName(LinkDirection direction) => direction == LinkDirection.Set ? "set" : "get";

    public static LinkDirection? ParseDirection(string wire) => wire switch
    {
        "set" => LinkDirection.Set,
        "get" => LinkDirection.Get,
        _ => null,
    };
}
