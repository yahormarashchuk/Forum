using System.Text.Json.Serialization;

namespace Forum.Protocol;

/// <summary>
/// The only serializer metadata for protocol messages. It knows protocol types and nothing else, so
/// it cannot serialize a private ledger, chat or Skill object even if one were passed by mistake.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
    NumberHandling = JsonNumberHandling.Strict,
    WriteIndented = false)]
[JsonSerializable(typeof(SealedPacket))]
internal sealed partial class ProtocolJsonContext : JsonSerializerContext;
