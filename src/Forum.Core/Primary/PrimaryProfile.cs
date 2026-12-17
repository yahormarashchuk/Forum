using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Forum.Core.Primary;

/// <summary>Wire family of a primary endpoint (docs/LLM-INTEGRATION.md). Model names are opaque in both.</summary>
public enum PrimaryTransport
{
    /// <summary>OpenAI-compatible Chat Completions with SSE deltas.</summary>
    OpenAiCompatible = 1,

    /// <summary>Ollama native /api/chat with an NDJSON stream and a done marker.</summary>
    OllamaNative = 2,
}

/// <summary>Where the endpoint is, decided from the configured URI only (never from a model or a DNS answer).</summary>
public enum EndpointLocality
{
    /// <summary>A loopback IP literal (127.0.0.0/8 or ::1).</summary>
    Loopback = 1,

    /// <summary>A private or link-local IP literal.</summary>
    Lan = 2,

    /// <summary>Any host name or public address.</summary>
    Remote = 3,
}

/// <summary>
/// Optional endpoint authentication: one header from an allow list whose value lives in the OS vault under
/// <see cref="SecretReference"/>. The profile never holds the secret itself.
/// </summary>
public sealed record PrimaryAuth(string HeaderName, string SecretReference, string? Scheme = null);

/// <summary>Separate connection, first-byte, idle (between stream reads) and total deadlines.</summary>
public sealed record PrimaryDeadlines(TimeSpan Connect, TimeSpan FirstByte, TimeSpan Idle, TimeSpan Total)
{
    public static PrimaryDeadlines Default { get; } = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(20));
}

/// <summary>Optional sampling and effort controls. Unsupported ones are dropped visibly, never silently replaced.</summary>
public sealed record PrimarySampling(double? Temperature = null, double? TopP = null, long? Seed = null, ReasoningEffort? Effort = null)
{
    public static PrimarySampling None { get; } = new();
}

/// <summary>
/// One configured primary endpoint (docs/LLM-INTEGRATION.md "Provider boundary"). Paths are relative to
/// <see cref="BaseUri"/>; a null <see cref="ModelsPath"/> means the server has no listing to probe.
/// </summary>
public sealed record PrimaryProfile(
    Guid Id,
    string Name,
    PrimaryTransport Transport,
    Uri BaseUri,
    string ChatPath,
    string? ModelsPath,
    string Model,
    int ContextTokens,
    int MaxOutputTokens)
{
    public PrimaryAuth? Auth { get; init; }

    public PrimarySampling Sampling { get; init; } = PrimarySampling.None;

    public PrimaryDeadlines Deadlines { get; init; } = PrimaryDeadlines.Default;

    /// <summary>Plain HTTP to a private-network address: a separate disclosure decision from loopback.</summary>
    public bool AllowLanHttp { get; init; }

    /// <summary>Explicit organization trust roots (PEM certificates). Normal validation applies when empty.</summary>
    public ImmutableArray<string> TrustRootsPem { get; init; } = [];

    /// <summary>Capabilities the owner switched off; they are never used, whatever a probe observes.</summary>
    public ImmutableArray<PrimaryCapability> DisabledCapabilities { get; init; } = [];

    /// <summary>A profile with the conventional paths of <paramref name="transport"/>.</summary>
    public static PrimaryProfile Create(string name, PrimaryTransport transport, Uri baseUri, string model, int contextTokens, int maxOutputTokens) =>
        new(
            Guid.NewGuid(),
            name,
            transport,
            baseUri,
            transport == PrimaryTransport.OllamaNative ? "api/chat" : "v1/chat/completions",
            transport == PrimaryTransport.OllamaNative ? "api/tags" : "v1/models",
            model,
            contextTokens,
            maxOutputTokens);

    /// <summary>The origin and chat path requests go to: what the user is shown as the destination.</summary>
    [JsonIgnore]
    public Uri ChatUri => new(BaseUri, ChatPath);

    [JsonIgnore]
    public EndpointLocality Locality => PrimaryProfileRules.LocalityOf(BaseUri);
}

/// <summary>
/// Profile metadata frozen for one turn or compilation run. <see cref="Fingerprint"/> changes with any field, so a
/// turn records exactly which destination, model and settings produced it. <see cref="Freeze"/> is the only way to
/// make one, so holding a frozen profile means holding a validated one.
/// </summary>
public sealed class FrozenProfile
{
    private FrozenProfile(PrimaryProfile profile, string fingerprint)
    {
        Profile = profile;
        Fingerprint = fingerprint;
    }

    public PrimaryProfile Profile { get; }

    public string Fingerprint { get; }

    public static FrozenProfile Freeze(PrimaryProfile profile)
    {
        var valid = PrimaryProfileRules.Validate(profile);
        var json = JsonSerializer.SerializeToUtf8Bytes(valid, PrimaryJsonContext.Default.PrimaryProfile);
        return new FrozenProfile(valid, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(json)));
    }
}

[JsonSourceGenerationOptions(
    UseStringEnumConverter = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PrimaryProfile))]
[JsonSerializable(typeof(CapabilityReport))]
public sealed partial class PrimaryJsonContext : JsonSerializerContext;
