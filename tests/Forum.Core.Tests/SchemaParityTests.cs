using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forum.Protocol;

namespace Forum.Core.Tests;

/// <summary>Keeps the published JSON Schema and the C# contract identical in shape and bounds.</summary>
public sealed class SchemaParityTests
{
    private static readonly Type[] ObjectTypes =
    [
        typeof(SealedPacket), typeof(PublicRequirement), typeof(InterfaceReference), typeof(DependencyInput),
        typeof(InputFile), typeof(PermittedChange), typeof(AcceptanceCriterion), typeof(Destination), typeof(PacketBudgets),
    ];

    public static TheoryData<string> TypeNames => [.. ObjectTypes.Select(t => t.Name)];

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void SchemaObjectIsClosedAndListsTheContractPropertiesInCanonicalOrder(string typeName)
    {
        var type = ObjectTypes.Single(t => t.Name == typeName);
        var schema = SchemaFor(typeName);
        var expected = PacketCodec.PropertiesOf(type).Select(p => p.Name).ToList();

        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(expected, schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(expected, schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void SchemaBoundsAndEnumsMatchTheImplementation(string typeName)
    {
        var type = ObjectTypes.Single(t => t.Name == typeName);
        var properties = SchemaFor(typeName).GetProperty("properties");
        foreach (var (name, propertyType) in PacketCodec.PropertiesOf(type))
        {
            var key = typeName + "." + name;
            var node = Resolve(properties.GetProperty(name));
            if (propertyType == typeof(string))
            {
                Assert.Equal(ProtocolLimits.StringLengths[key], node.GetProperty("maxLength").GetInt32());
            }
            else if (propertyType.IsEnum)
            {
                Assert.Equal(EnumNames(propertyType), node.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
            }
            else if (IsList(propertyType, out var element))
            {
                Assert.Equal(ProtocolLimits.ArrayCounts[key], node.GetProperty("maxItems").GetInt32());
                Assert.Equal(ProtocolLimits.NonEmptyArrays.Contains(key) ? 1 : 0,
                    node.TryGetProperty("minItems", out var min) ? min.GetInt32() : 0);
                var items = Resolve(node.GetProperty("items"));
                if (element == typeof(string))
                {
                    Assert.Equal(ProtocolLimits.StringLengths[key + "[]"], items.GetProperty("maxLength").GetInt32());
                }
                else if (element.IsEnum)
                {
                    Assert.Equal(EnumNames(element), items.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
                }
            }
        }
    }

    [Fact]
    public void EveryStringAndArrayHasABoundAndNoBoundIsStale()
    {
        var keys = new List<string>();
        foreach (var type in ObjectTypes)
        {
            foreach (var (name, propertyType) in PacketCodec.PropertiesOf(type))
            {
                if (propertyType == typeof(string))
                {
                    keys.Add(type.Name + "." + name);
                }
                else if (IsList(propertyType, out var element))
                {
                    keys.Add("A:" + type.Name + "." + name);
                    if (element == typeof(string))
                    {
                        keys.Add(type.Name + "." + name + "[]");
                    }
                }
            }
        }

        Assert.Equal(keys.Where(k => !k.StartsWith("A:", StringComparison.Ordinal)).Order(), ProtocolLimits.StringLengths.Keys.Order());
        Assert.Equal(keys.Where(k => k.StartsWith("A:", StringComparison.Ordinal)).Select(k => k[2..]).Order(), ProtocolLimits.ArrayCounts.Keys.Order());
    }

    [Fact]
    public void SchemaDeclaresTheSupportedVersion()
    {
        Assert.Equal(ProtocolLimits.SchemaVersion, Vectors.Schema().GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetString());
    }

    private static JsonElement SchemaFor(string typeName) =>
        typeName == nameof(SealedPacket) ? Vectors.Schema() : Vectors.Schema().GetProperty("$defs").GetProperty(typeName);

    private static JsonElement Resolve(JsonElement node) =>
        node.TryGetProperty("$ref", out var reference)
            ? Vectors.Schema().GetProperty("$defs").GetProperty(reference.GetString()!.Split('/')[^1])
            : node;

    private static bool IsList(Type type, out Type element)
    {
        element = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? type.GetGenericArguments()[0] : typeof(void);
        return element != typeof(void);
    }

    private static string[] EnumNames(Type type) =>
        [.. type.GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()!.Name)];
}

public sealed class SchemaPatternParityTests
{
    private static readonly Dictionary<string, string> Patterns = new(StringComparer.Ordinal)
    {
        ["SealedPacket.taskId"] = ProtocolPatterns.LocalId,
        ["SealedPacket.buildRecipeId"] = ProtocolPatterns.LocalId,
        ["SealedPacket.expiresAt"] = ProtocolPatterns.ExpiresAt,
        ["PublicRequirement.id"] = ProtocolPatterns.LocalId,
        ["InterfaceReference.name"] = ProtocolPatterns.ContractName,
        ["InterfaceReference.version"] = ProtocolPatterns.Version,
        ["DependencyInput.name"] = ProtocolPatterns.LocalId,
        ["DependencyInput.digest"] = ProtocolPatterns.Digest,
        ["InputFile.digest"] = ProtocolPatterns.Digest,
        ["AcceptanceCriterion.id"] = ProtocolPatterns.LocalId,
    };

    // Paths carry a coarse schema pattern; segment and whole-path rules are semantic (PacketValidator).
    private static readonly HashSet<string> PathFields = new(StringComparer.Ordinal)
    {
        "InterfaceReference.source", "InputFile.path", "PermittedChange.path",
    };

    [Fact]
    public void EveryImplementationPatternEndsWithAbsoluteEndAnchor()
    {
        foreach (var pattern in typeof(ProtocolPatterns).GetFields().Select(f => (string)f.GetRawConstantValue()!))
        {
            Assert.StartsWith("^", pattern, StringComparison.Ordinal);
            Assert.EndsWith(@"\z", pattern, StringComparison.Ordinal);
            Assert.DoesNotContain("$", pattern, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SchemaPatternsMatchTheImplementationAndNoneIsUnmapped()
    {
        var schema = Vectors.Schema();
        var seen = new List<string>();
        foreach (var (typeName, node) in Objects(schema))
        {
            foreach (var property in node.GetProperty("properties").EnumerateObject())
            {
                var key = typeName + "." + property.Name;
                if (!property.Value.TryGetProperty("pattern", out var pattern) || PathFields.Contains(key))
                {
                    continue;
                }

                seen.Add(key);
                Assert.True(Patterns.TryGetValue(key, out var expected), key + " has an unmapped schema pattern");
                Assert.Equal(expected[..^2] + "$", pattern.GetString());
            }
        }

        Assert.Equal(Patterns.Keys.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("SealedPacket", "revision", 1, ProtocolLimits.MaxRevision)]
    [InlineData("InputFile", "size", 0, ProtocolLimits.MaxInputFileBytes)]
    [InlineData("PacketBudgets", "maxResultBytes", 1, ProtocolLimits.MaxResultBytes)]
    [InlineData("PacketBudgets", "maxResultFiles", 1, ProtocolLimits.MaxResultFiles)]
    [InlineData("PacketBudgets", "maxDurationSeconds", 1, ProtocolLimits.MaxDurationSeconds)]
    public void SchemaIntegerBoundsMatchTheImplementation(string typeName, string property, long minimum, long maximum)
    {
        var node = Objects(Vectors.Schema()).Single(o => o.Name == typeName).Node.GetProperty("properties").GetProperty(property);

        Assert.Equal("integer", node.GetProperty("type").GetString());
        Assert.Equal(minimum, node.GetProperty("minimum").GetInt64());
        Assert.Equal(maximum, node.GetProperty("maximum").GetInt64());
    }

    private static IEnumerable<(string Name, System.Text.Json.JsonElement Node)> Objects(System.Text.Json.JsonElement schema)
    {
        yield return (nameof(SealedPacket), schema);
        foreach (var definition in schema.GetProperty("$defs").EnumerateObject())
        {
            yield return (definition.Name, definition.Value);
        }
    }
}
