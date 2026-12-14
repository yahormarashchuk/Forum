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
