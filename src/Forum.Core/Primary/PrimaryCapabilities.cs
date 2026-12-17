using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Forum.Core.Primary;

/// <summary>Controls and behaviors probed per endpoint and model. Supported controls are not quality claims.</summary>
public enum PrimaryCapability
{
    ModelListing = 1,
    TextReply = 2,
    Streaming = 3,
    StreamTermination = 4,
    JsonMode = 5,
    JsonSchema = 6,
    ToolCalls = 7,
    Usage = 8,
    StreamUsage = 9,
    Temperature = 10,
    TopP = 11,
    Seed = 12,
    ReasoningEffort = 13,
}

/// <summary>docs/LLM-INTEGRATION.md: unknown, declared, observed working, observed failing or administratively disabled.</summary>
public enum CapabilityState
{
    Unknown = 0,
    Declared = 1,
    ObservedWorking = 2,
    ObservedFailing = 3,
    Disabled = 4,
}

/// <summary>One probe result. <see cref="Detail"/> is a code (for example HTTP_400 or not_listed), never content.</summary>
public sealed record CapabilityObservation(PrimaryCapability Capability, CapabilityState State, string? Detail = null);

/// <summary>
/// Probe results for one endpoint, model and auth scope. <see cref="CacheKey"/> covers origin and path, auth scope
/// fingerprint, server version, model and adapter version, so any change starts a fresh report.
/// </summary>
public sealed record CapabilityReport(
    string CacheKey,
    string Destination,
    string Model,
    string? ServerVersion,
    string AdapterVersion,
    DateTimeOffset ObservedAt,
    DateTimeOffset ExpiresAt,
    ImmutableArray<CapabilityObservation> Observations)
{
    public static TimeSpan DefaultLifetime { get; } = TimeSpan.FromHours(24);

    public CapabilityState State(PrimaryCapability capability) =>
        Observations.FirstOrDefault(o => o.Capability == capability)?.State ?? CapabilityState.Unknown;

    public bool IsFresh(DateTimeOffset now) => now >= ObservedAt && now < ExpiresAt;

    /// <summary>The key a report for this profile, server version and adapter would be cached under.</summary>
    public static string KeyFor(PrimaryProfile profile, string? serverVersion, string adapterVersion)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var scope = profile.Auth is { } auth ? auth.HeaderName.ToUpperInvariant() + "|" + auth.SecretReference : "none";
        var material = string.Join('\n', "forum-capability-v1", profile.Transport, profile.ChatUri.AbsoluteUri, profile.ModelsPath ?? "", scope, serverVersion ?? "", profile.Model, adapterVersion);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}

/// <summary>Whether a requested optional setting goes on the wire, and why not when it does not.</summary>
public enum SettingDisposition
{
    Sent = 1,
    Dropped = 2,
    Downgraded = 3,
}

/// <summary>A visible record of what happened to one requested setting.</summary>
public sealed record SettingDecision(string Setting, SettingDisposition Disposition, string Reason);

/// <summary>
/// The options actually sent for one call, plus a decision per requested setting. Optional sampling and effort
/// controls that are disabled or observed failing are dropped and listed; a failing schema mode downgrades to JSON
/// mode; the model is never changed.
/// </summary>
public sealed record PrimaryRequestPlan(ChatOptions Options, ImmutableArray<SettingDecision> Decisions)
{
    /// <summary>The profile the plan was made for; the turn runner budgets the request against it before sending.</summary>
    public PrimaryProfile? Profile { get; init; }

    public static PrimaryRequestPlan Create(FrozenProfile frozen, CapabilityReport? report, ChatOptions? requested = null)
    {
        ArgumentNullException.ThrowIfNull(frozen);
        var profile = frozen.Profile;
        if (requested?.ModelId is { } model && model != profile.Model)
        {
            throw new PrimaryProfileException("MODEL_OVERRIDE_REFUSED");
        }

        var options = requested?.Clone() ?? new ChatOptions();
        options.ModelId = profile.Model;
        options.MaxOutputTokens = Math.Min(options.MaxOutputTokens ?? profile.MaxOutputTokens, profile.MaxOutputTokens);
        options.Temperature ??= (float?)profile.Sampling.Temperature;
        options.TopP ??= (float?)profile.Sampling.TopP;
        options.Seed ??= profile.Sampling.Seed;
        if (options.Reasoning is null && profile.Sampling.Effort is { } effort)
        {
            options.Reasoning = new ReasoningOptions { Effort = effort };
        }

        var decisions = ImmutableArray.CreateBuilder<SettingDecision>();
        CapabilityState Effective(PrimaryCapability capability) =>
            profile.DisabledCapabilities.Contains(capability) ? CapabilityState.Disabled : report?.State(capability) ?? CapabilityState.Unknown;

        bool Keep(string setting, PrimaryCapability capability)
        {
            var state = Effective(capability);
            if (state is CapabilityState.Disabled or CapabilityState.ObservedFailing)
            {
                decisions.Add(new SettingDecision(setting, SettingDisposition.Dropped, state == CapabilityState.Disabled ? "disabled in profile" : "observed failing on this endpoint and model"));
                return false;
            }

            decisions.Add(new SettingDecision(setting, SettingDisposition.Sent, state == CapabilityState.ObservedWorking ? "observed working" : "not yet observed"));
            return true;
        }

        if (options.Temperature is not null && !Keep("temperature", PrimaryCapability.Temperature))
        {
            options.Temperature = null;
        }

        if (options.TopP is not null && !Keep("top_p", PrimaryCapability.TopP))
        {
            options.TopP = null;
        }

        if (options.Seed is not null && !Keep("seed", PrimaryCapability.Seed))
        {
            options.Seed = null;
        }

        if (options.Reasoning is not null && !Keep("reasoning_effort", PrimaryCapability.ReasoningEffort))
        {
            options.Reasoning = null;
        }

        if (options.Tools is { Count: > 0 } && !Keep("tools", PrimaryCapability.ToolCalls))
        {
            options.Tools = null;
            options.ToolMode = null;
        }

        if (options.ResponseFormat is ChatResponseFormatJson { Schema: not null } && Effective(PrimaryCapability.JsonSchema) is CapabilityState.Disabled or CapabilityState.ObservedFailing)
        {
            if (Effective(PrimaryCapability.JsonMode) is CapabilityState.Disabled or CapabilityState.ObservedFailing)
            {
                options.ResponseFormat = null;
                decisions.Add(new SettingDecision("response_format", SettingDisposition.Dropped, "neither schema nor JSON mode works; the schema is stated in the prompt and the answer is parsed strictly"));
            }
            else
            {
                options.ResponseFormat = ChatResponseFormat.Json;
                decisions.Add(new SettingDecision("response_format", SettingDisposition.Downgraded, "schema mode observed failing; JSON mode with strict validation"));
            }
        }
        else if (options.ResponseFormat is ChatResponseFormatJson { Schema: null } && !Keep("response_format", PrimaryCapability.JsonMode))
        {
            options.ResponseFormat = null;
        }
        else if (options.ResponseFormat is ChatResponseFormatJson)
        {
            Keep("response_format", PrimaryCapability.JsonSchema);
        }

        return new PrimaryRequestPlan(options, decisions.ToImmutable()) { Profile = profile };
    }
}
