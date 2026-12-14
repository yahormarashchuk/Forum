using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Forum.Protocol;

/// <summary>The outcome of strict packet parsing: a packet only when no error was found.</summary>
public sealed record PacketParseResult(SealedPacket? Packet, string? Digest, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Packet is not null;
}

/// <summary>
/// Canonical encoding, digest and strict decoding of SealedPacket v1. Canonical bytes are
/// <see cref="CanonicalJson"/> text of the members in declaration order; a packet's identity is the SHA-256
/// of exactly those bytes.
/// </summary>
public static class PacketCodec
{
    private static readonly HashSet<string> PrivateFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "conversation", "conversationid", "chat", "chatid", "chats", "message", "messageid", "messages",
        "history", "transcript", "reasoning", "thinking", "memory", "memories", "ledger", "requirementrevision",
        "sourcespan", "sourcespans", "tracelink", "tracelinks", "trace", "skill", "skills", "skillid",
        "plandraft", "taskdraft", "privatenotes", "notes", "approval", "approvedby", "approver",
        "credential", "credentials", "token", "apikey", "password", "secret", "absolutepath", "workspaceid",
    };

    private static readonly JsonSerializerOptions Options = ProtocolJsonContext.Default.Options;

    private static JsonTypeInfo<SealedPacket> PacketInfo => (JsonTypeInfo<SealedPacket>)Options.GetTypeInfo(typeof(SealedPacket));

    /// <summary>Serializes to canonical bytes. The packet is validated first; invalid packets are never encoded.</summary>
    public static byte[] Encode(SealedPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        var diagnostics = PacketValidator.Validate(packet);
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            throw new InvalidOperationException("Packet is invalid: " + string.Join(", ", diagnostics.Select(d => d.Code + " " + d.Field)));
        }

        return Canonical(packet);
    }

    /// <summary>"sha256:" followed by the lowercase hex SHA-256 of the given bytes.</summary>
    public static string Digest(ReadOnlySpan<byte> bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Strictly decodes canonical packet bytes. Any error yields no packet.</summary>
    public static PacketParseResult Decode(ReadOnlySpan<byte> bytes)
    {
        var bag = new DiagnosticBag();
        if (bytes.Length > ProtocolLimits.MaxPacketBytes)
        {
            bag.Error(DiagnosticCodes.PacketTooLarge, string.Empty, $"Packet exceeds {ProtocolLimits.MaxPacketBytes} bytes.");
            return new(null, null, bag.Items);
        }

        JsonDocument document;
        try
        {
            // Parser depth is generous; the protocol depth limit is reported precisely by the walk below.
            document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            bag.Error(DiagnosticCodes.MalformedJson, string.Empty, "Packet is not well-formed UTF-8 JSON within parser limits.");
            return new(null, null, bag.Items);
        }

        using (document)
        {
            if (Depth(document.RootElement) > ProtocolLimits.MaxDepth)
            {
                bag.Error(DiagnosticCodes.DepthExceeded, string.Empty, $"Nesting exceeds depth {ProtocolLimits.MaxDepth}.");
                return new(null, null, bag.Items);
            }

            try
            {
                CheckStructure(document.RootElement, typeof(SealedPacket), "SealedPacket", string.Empty, bag);
            }
            catch (InvalidOperationException)
            {
                // System.Text.Json refuses to unescape an unpaired surrogate (in a name or value).
                bag.Error(DiagnosticCodes.UnsafeText, string.Empty, "Text contains an unpaired surrogate escape.");
            }
        }

        if (bag.HasErrors)
        {
            return new(null, null, bag.Items);
        }

        SealedPacket? packet;
        try
        {
            packet = JsonSerializer.Deserialize(bytes, PacketInfo);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException)
        {
            bag.Error(DiagnosticCodes.InvalidValue, string.Empty, "Packet does not match protocol v1 types.");
            return new(null, null, bag.Items);
        }

        if (packet is null)
        {
            bag.Error(DiagnosticCodes.InvalidType, string.Empty, "Packet must be a JSON object.");
            return new(null, null, bag.Items);
        }

        bag.AddRange(PacketValidator.Validate(packet));
        if (bag.HasErrors)
        {
            return new(null, null, bag.Items);
        }

        if (!bytes.SequenceEqual(Canonical(packet)))
        {
            bag.Error(DiagnosticCodes.NonCanonical, string.Empty, "Packet bytes are not in canonical v1 encoding.");
            return new(null, null, bag.Items);
        }

        return new(packet, Digest(bytes), bag.Items);
    }

    private static byte[] Canonical(SealedPacket packet)
    {
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(packet, PacketInfo));
        return CanonicalJson.Write(document.RootElement);
    }

    /// <summary>The JSON property names of a protocol object type, in canonical order (used by schema parity tests).</summary>
    public static IReadOnlyList<(string Name, Type Type)> PropertiesOf(Type type) =>
        [.. Options.GetTypeInfo(type).Properties.Select(p => (p.Name, p.PropertyType))];

    /// <summary>Container nesting depth: a scalar is 0, an object or array is 1 plus its deepest child.</summary>
    private static int Depth(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => 1 + element.EnumerateObject().Select(m => Depth(m.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => 1 + element.EnumerateArray().Select(Depth).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    private static void CheckStructure(JsonElement element, Type type, string typeName, string pointer, DiagnosticBag bag)
    {
        var info = Options.GetTypeInfo(type);
        if (element.ValueKind != JsonValueKind.Object)
        {
            bag.Error(DiagnosticCodes.InvalidType, pointer, "Expected an object.");
            return;
        }

        var properties = info.Properties.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in element.EnumerateObject())
        {
            var memberPointer = pointer + "/" + EscapePointer(member.Name);
            if (!seen.Add(member.Name))
            {
                bag.Error(DiagnosticCodes.DuplicateField, memberPointer, "Field " + DiagnosticBag.Token(member.Name) + " appears more than once.");
                continue;
            }

            if (!properties.TryGetValue(member.Name, out var property))
            {
                var normalized = member.Name.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
                if (PrivateFieldNames.Contains(normalized))
                {
                    bag.Error(DiagnosticCodes.PrivateField, memberPointer, "Field " + DiagnosticBag.Token(member.Name) + " names private data and is never part of a packet.");
                }
                else
                {
                    bag.Error(DiagnosticCodes.UnknownField, memberPointer, "Field " + DiagnosticBag.Token(member.Name) + " is not part of protocol v1.");
                }

                continue;
            }

            CheckValue(member.Value, property.PropertyType, typeName + "." + property.Name, memberPointer, bag);
        }

        foreach (var property in info.Properties.Where(p => p.IsRequired && !seen.Contains(p.Name)))
        {
            bag.Error(DiagnosticCodes.MissingField, pointer + "/" + property.Name, "Required field is missing.");
        }
    }

    private static void CheckValue(JsonElement value, Type type, string key, string pointer, DiagnosticBag bag)
    {
        if (type == typeof(string))
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                bag.Error(DiagnosticCodes.InvalidType, pointer, "Expected a string.");
                return;
            }

            var max = ProtocolLimits.StringLengths[key];
            if (value.GetString()!.EnumerateRunes().Count() > max)
            {
                bag.Error(DiagnosticCodes.TooLong, pointer, $"Text exceeds {max} characters.");
            }

            return;
        }

        if (type == typeof(int) || type == typeof(long))
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number)
                || (type == typeof(int) && number is < int.MinValue or > int.MaxValue))
            {
                bag.Error(DiagnosticCodes.InvalidType, pointer, "Expected an integer.");
            }

            return;
        }

        if (type.IsEnum)
        {
            var names = EnumNames(type);
            if (value.ValueKind != JsonValueKind.String || !names.Contains(value.GetString()!))
            {
                bag.Error(DiagnosticCodes.InvalidValue, pointer, "Expected one of: " + string.Join(", ", names) + ".");
            }

            return;
        }

        var info = Options.GetTypeInfo(type);
        if (info.Kind == JsonTypeInfoKind.Enumerable)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                bag.Error(DiagnosticCodes.InvalidType, pointer, "Expected an array.");
                return;
            }

            var count = value.GetArrayLength();
            var max = ProtocolLimits.ArrayCounts[key];
            if (count > max)
            {
                bag.Error(DiagnosticCodes.TooManyItems, pointer, $"At most {max} items are allowed.");
                return;
            }

            if (count == 0 && ProtocolLimits.NonEmptyArrays.Contains(key))
            {
                bag.Error(DiagnosticCodes.EmptyCollection, pointer, "At least one item is required.");
            }

            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                CheckValue(item, info.ElementType!, key + "[]", pointer + "/" + index++, bag);
            }

            return;
        }

        CheckStructure(value, type, type.Name, pointer, bag);
    }

    private static string[] EnumNames(Type type) =>
        [.. type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? f.Name)];

    private static string EscapePointer(string name) =>
        name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
