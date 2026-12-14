using System.Reflection;
using System.Text;
using System.Text.Json;
using Forum.Core.Approval;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Core.Tests;

/// <summary>No serializer or type path can carry private planning data into a protocol message.</summary>
public sealed class ProtocolBoundaryTests
{
    private static readonly JsonSerializerOptions ReflectionOptions = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    [Fact]
    public void EveryTypeReachableFromThePacketIsAProtocolTypeOrPrimitive()
    {
        var seen = new HashSet<Type>();
        var pending = new Stack<Type>([typeof(SealedPacket)]);
        while (pending.TryPop(out var type))
        {
            if (!seen.Add(type) || type == typeof(string) || type.IsPrimitive)
            {
                continue;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                pending.Push(type.GetGenericArguments()[0]);
                continue;
            }

            Assert.True(type.Namespace == "Forum.Protocol", $"{type.FullName} is reachable from SealedPacket");
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                pending.Push(property.PropertyType);
            }
        }
    }

    [Theory]
    [InlineData(typeof(RequirementRevision))]
    [InlineData(typeof(TraceLink))]
    [InlineData(typeof(RequirementLedger))]
    [InlineData(typeof(MessageRevisionRef))]
    [InlineData(typeof(PacketApproval))]
    public void ProtocolSerializerHasNoMetadataForPrivateTypes(Type type)
    {
        var context = typeof(SealedPacket).Assembly.GetType("Forum.Protocol.ProtocolJsonContext")!;
        var instance = (System.Text.Json.Serialization.JsonSerializerContext)context.GetProperty("Default")!.GetValue(null)!;

        Assert.Null(instance.GetTypeInfo(type));
    }

    [Fact]
    public void ProtocolSerializerCannotSerializeAPrivateObjectPassedAsObject()
    {
        var context = typeof(SealedPacket).Assembly.GetType("Forum.Protocol.ProtocolJsonContext")!;
        var instance = (System.Text.Json.Serialization.JsonSerializerContext)context.GetProperty("Default")!.GetValue(null)!;
        object requirement = LedgerFixtures.Requirement("R1", RequirementPriority.Critical, RequirementStatus.Accepted);

        Assert.ThrowsAny<NotSupportedException>(() => JsonSerializer.Serialize(requirement, typeof(object), instance));
    }

    [Fact]
    public void LedgerDiagnosticsAreNotProtocolDiagnostics()
    {
        // Gate findings name private requirement IDs; their type must not be relayable as a protocol message.
        Assert.NotEqual("Forum.Protocol", typeof(LedgerDiagnostic).Namespace);
        Assert.DoesNotContain(typeof(Diagnostic).GetProperties(), p => p.PropertyType == typeof(RequirementId?) || p.PropertyType == typeof(RequirementId));
    }

    [Fact]
    public void ProtocolSourceReferencesNoOtherForumNamespace()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Forum.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", "Protocol"), "*.cs"))
        {
            foreach (var line in File.ReadLines(file).Where(l => l.TrimStart().StartsWith("using ", StringComparison.Ordinal)))
            {
                Assert.DoesNotContain("Forum.", line, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void PrivateLedgerCanariesNeverReachPacketBytesOrApprovalOutcome()
    {
        var packet = Vectors.Valid("session-renewal");
        var (ledger, links) = LedgerFixtures.Accepted();

        var result = ApprovalGate.Evaluate(packet, ledger, links, LedgerFixtures.Now);
        var reencoded = PacketCodec.Encode(result.Packet!);

        Assert.DoesNotContain(LedgerFixtures.Canary, Encoding.UTF8.GetString(reencoded), StringComparison.Ordinal);
        Assert.Equal(packet, reencoded);
        Assert.All(result.PacketDiagnostics, d => Assert.DoesNotContain(LedgerFixtures.Canary, d.Message, StringComparison.Ordinal));
        Assert.All(result.LedgerDiagnostics, d => Assert.DoesNotContain(LedgerFixtures.Canary, d.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void AReflectionSerializerWouldLeakTheLedgerWhichIsWhyTheProtocolNeverUsesOne()
    {
        // Control case: proves the canary is detectable when private data is serialized at all.
        var requirement = LedgerFixtures.Requirement("R1", RequirementPriority.Critical, RequirementStatus.Accepted);
        var leaked = JsonSerializer.Serialize(requirement, ReflectionOptions);

        Assert.Contains(LedgerFixtures.Canary, leaked, StringComparison.Ordinal);
    }
}
