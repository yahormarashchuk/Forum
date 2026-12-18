using System.Collections.Immutable;
using System.Text.Json;
using Forum.Core.Primary;
using Microsoft.Extensions.AI;

namespace Forum.Platform.Primary;

/// <summary>One probe the user can see before it runs: what is asked and where it goes. Content is synthetic.</summary>
public sealed record ProbeStep(PrimaryCapability Capability, string Request);

/// <summary>The destination and the synthetic requests a probe run will make.</summary>
public sealed record ProbePlan(string Destination, string Model, ImmutableArray<ProbeStep> Steps);

/// <summary>
/// Observes what one endpoint and model actually do (docs/LLM-INTEGRATION.md "capability probes"): a model listing
/// establishes discoverability only; a tiny text reply, stream termination, JSON mode, a closed-schema value, tool
/// arguments, usage counters and each optional control are tested separately with synthetic content. Reads are
/// retried with backoff; generations are not. Disabled capabilities are recorded as such and never probed.
/// </summary>
public sealed class CapabilityProber(TimeProvider time)
{
    public const int ProbeOutputTokens = 64;
    public const int MaxReadAttempts = 3;

    internal const string TextPrompt = "Reply with the single word: ok";
    internal const string JsonPrompt = "Return a JSON object with one key \"ok\" whose value is true.";
    internal const string SchemaPrompt = "What is 2 + 3? Give the answer in the requested JSON format.";
    internal const string ToolPrompt = "Call the record_number tool with value 7.";

    private static readonly JsonElement AnswerSchema = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"integer"}},"required":["answer"],"additionalProperties":false}""").RootElement.Clone();
    private static readonly AIFunctionDeclaration RecordNumber = AIFunctionFactory.CreateDeclaration(
        "record_number",
        "Records one integer.",
        JsonDocument.Parse("""{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}""").RootElement.Clone());

    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));

    public TimeSpan Lifetime { get; init; } = CapabilityReport.DefaultLifetime;

    public static ProbePlan Describe(FrozenProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var p = profile.Profile;
        var steps = ImmutableArray.CreateBuilder<ProbeStep>();
        if (p.ModelsPath is { } path)
        {
            steps.Add(new ProbeStep(PrimaryCapability.ModelListing, "GET " + new Uri(p.BaseUri, path).AbsoluteUri));
        }

        steps.Add(new ProbeStep(PrimaryCapability.TextReply, TextPrompt));
        steps.Add(new ProbeStep(PrimaryCapability.Streaming, TextPrompt + " (streamed)"));
        steps.Add(new ProbeStep(PrimaryCapability.JsonMode, JsonPrompt));
        steps.Add(new ProbeStep(PrimaryCapability.JsonSchema, SchemaPrompt));
        steps.Add(new ProbeStep(PrimaryCapability.ToolCalls, ToolPrompt));
        foreach (var control in new[] { PrimaryCapability.Temperature, PrimaryCapability.TopP, PrimaryCapability.Seed, PrimaryCapability.ReasoningEffort })
        {
            steps.Add(new ProbeStep(control, TextPrompt + " (with " + control + ")"));
        }

        return new ProbePlan(p.ChatUri.AbsoluteUri, p.Model, [.. steps.Where(s => !p.DisabledCapabilities.Contains(s.Capability))]);
    }

    public async Task<CapabilityReport> ProbeAsync(FrozenProfile profile, string? secret, IPrimaryTelemetry? telemetry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var p = profile.Profile;
        var observed = new Dictionary<PrimaryCapability, CapabilityObservation>();
        string? halted = null;
        bool Skip(PrimaryCapability capability)
        {
            if (p.DisabledCapabilities.Contains(capability))
            {
                observed[capability] = new CapabilityObservation(capability, CapabilityState.Disabled, "disabled_in_profile");
                return true;
            }

            // After an auth, rate-limit, TLS or connection failure further probes would only spend quota on the same error.
            if (halted is not null)
            {
                observed[capability] = new CapabilityObservation(capability, CapabilityState.Unknown, "skipped_after_" + halted);
                return true;
            }

            return false;
        }

        void Set(PrimaryCapability capability, bool working, string detail) =>
            observed[capability] = new CapabilityObservation(capability, working ? CapabilityState.ObservedWorking : CapabilityState.ObservedFailing, detail);

        using var client = PrimaryClients.Create(profile, secret, telemetry, streamUsage: !p.DisabledCapabilities.Contains(PrimaryCapability.StreamUsage));
        var version = await ReadAsync(() => client.ServerVersionAsync(cancellationToken), cancellationToken).ConfigureAwait(false) is (true, var v, _) ? v : null;

        if (!Skip(PrimaryCapability.ModelListing))
        {
            if (p.ModelsPath is null)
            {
                observed[PrimaryCapability.ModelListing] = new CapabilityObservation(PrimaryCapability.ModelListing, CapabilityState.Unknown, "no_listing_path");
            }
            else
            {
                var (ok, models, code) = await ReadAsync(() => client.ListModelsAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                Set(PrimaryCapability.ModelListing, ok, ok ? (models!.Value.Contains(p.Model) ? "listed" : "not_listed") : code!);
                if (!ok && IsFatal(code!, generation: false))
                {
                    halted = code;
                }
            }
        }

        // Every generation probe carries the profile's own reasoning setting: a thinking model probed without it can
        // spend the whole probe budget on (dropped) reasoning and look unable to answer.
        var effort = p.DisabledCapabilities.Contains(PrimaryCapability.ReasoningEffort) ? null : p.Sampling.Effort;
        ChatOptions Options(Action<ChatOptions>? configure = null)
        {
            var options = new ChatOptions
            {
                MaxOutputTokens = Math.Min(ProbeOutputTokens, p.MaxOutputTokens),
                Reasoning = effort is { } configured ? new ReasoningOptions { Effort = configured } : null,
            };
            configure?.Invoke(options);
            return options;
        }

        // Text reply, and whether the endpoint reports usage on it.
        if (!Skip(PrimaryCapability.TextReply))
        {
            var (response, code) = await GenerateAsync(client, TextPrompt, Options(), cancellationToken).ConfigureAwait(false);
            Set(PrimaryCapability.TextReply, response is { Text.Length: > 0 }, response is null ? code! : response.Text.Length > 0 ? "nonempty" : "empty");
            if (response is null && IsFatal(code!, generation: true))
            {
                halted = code;
            }

            if (response is not null && !Skip(PrimaryCapability.Usage))
            {
                Set(PrimaryCapability.Usage, response.Usage is { InputTokenCount: not null, OutputTokenCount: not null }, response.Usage is null ? "absent" : "counts");
            }
        }

        // Streaming and its end marker, observed separately.
        if (!Skip(PrimaryCapability.Streaming))
        {
            var deltas = 0;
            var usage = false;
            string? failure = null;
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, TextPrompt)], Options(), cancellationToken).ConfigureAwait(false))
                {
                    deltas += update.Contents.Count(c => c is TextContent { Text.Length: > 0 });
                    usage |= update.Contents.Any(c => c is UsageContent);
                }
            }
            catch (PrimaryEndpointException e)
            {
                failure = e.Code;
            }

            Set(PrimaryCapability.Streaming, deltas > 0, failure is null || deltas > 0 ? "deltas=" + deltas : failure);
            if (!Skip(PrimaryCapability.StreamTermination))
            {
                Set(PrimaryCapability.StreamTermination, failure is null, failure ?? "end_marker");
            }

            if (failure is null && !Skip(PrimaryCapability.StreamUsage))
            {
                Set(PrimaryCapability.StreamUsage, usage, usage ? "counts" : "absent");
            }
        }

        if (!Skip(PrimaryCapability.JsonMode))
        {
            var (response, code) = await GenerateAsync(client, JsonPrompt, Options(o => o.ResponseFormat = ChatResponseFormat.Json), cancellationToken).ConfigureAwait(false);
            Set(PrimaryCapability.JsonMode, response is not null && IsObject(response.Text), response is null ? code! : IsObject(response.Text) ? "object" : "invalid_json");
        }

        if (!Skip(PrimaryCapability.JsonSchema))
        {
            var (response, code) = await GenerateAsync(client, SchemaPrompt, Options(o => o.ResponseFormat = ChatResponseFormat.ForJsonSchema(AnswerSchema, "answer")), cancellationToken).ConfigureAwait(false);
            var valid = response is not null && MatchesAnswerSchema(response.Text);
            Set(PrimaryCapability.JsonSchema, valid, response is null ? code! : valid ? "closed_schema_value" : "schema_violated");
        }

        if (!Skip(PrimaryCapability.ToolCalls))
        {
            var (response, code) = await GenerateAsync(client, ToolPrompt, Options(o => { o.Tools = [RecordNumber]; o.ToolMode = ChatToolMode.RequireAny; }), cancellationToken).ConfigureAwait(false);
            var call = response?.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().FirstOrDefault();
            var valid = call is { Name: "record_number", Exception: null, Arguments: { } args } && args.TryGetValue("value", out var value) && value is JsonElement { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out _);
            Set(PrimaryCapability.ToolCalls, valid, response is null ? code! : call is null ? "no_tool_call" : valid ? "arguments_valid" : "arguments_invalid");
        }

        foreach (var (capability, configure) in new (PrimaryCapability, Action<ChatOptions>)[]
        {
            (PrimaryCapability.Temperature, o => o.Temperature = 0.2f),
            (PrimaryCapability.TopP, o => o.TopP = 0.9f),
            (PrimaryCapability.Seed, o => o.Seed = 7),
            (PrimaryCapability.ReasoningEffort, o => o.Reasoning = new ReasoningOptions { Effort = effort ?? ReasoningEffort.Low }),
        })
        {
            if (!Skip(capability))
            {
                // Acceptance only: a control the server accepts may still be ignored by the model.
                var (response, code) = await GenerateAsync(client, TextPrompt, Options(configure), cancellationToken).ConfigureAwait(false);
                Set(capability, response is not null, response is null ? code! : "accepted");
            }
        }

        foreach (var capability in Enum.GetValues<PrimaryCapability>().Where(c => halted is not null && !observed.ContainsKey(c)))
        {
            Skip(capability);
        }

        var now = _time.GetUtcNow();
        return new CapabilityReport(
            CapabilityReport.KeyFor(p, version, client.AdapterVersion),
            p.ChatUri.AbsoluteUri,
            p.Model,
            version,
            client.AdapterVersion,
            now,
            now + Lifetime,
            [.. observed.Values.OrderBy(o => o.Capability)]);
    }

    private static async Task<(ChatResponse? Response, string? Code)> GenerateAsync(PrimaryChatClient client, string prompt, ChatOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return (await client.GetResponseAsync([new ChatMessage(ChatRole.User, prompt)], options, cancellationToken).ConfigureAwait(false), null);
        }
        catch (PrimaryEndpointException e)
        {
            return (null, e.Code + (e.StatusCode is { } status ? "_" + (int)status : string.Empty));
        }
    }

    private async Task<(bool Ok, T? Value, string? Code)> ReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (true, await read().ConfigureAwait(false), null);
            }
            catch (PrimaryEndpointException e) when (attempt < MaxReadAttempts && (e.Code is PrimaryErrorCodes.RateLimited or PrimaryErrorCodes.ConnectFailed || e.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable))
            {
                var delay = e.RetryAfter is { } after && after < TimeSpan.FromSeconds(10) ? after : TimeSpan.FromMilliseconds(250 * (1 << attempt));
                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (PrimaryEndpointException e)
            {
                return (false, default, e.Code + (e.StatusCode is { } status ? "_" + (int)status : string.Empty));
            }
        }
    }

    /// <summary>
    /// Failures that every later probe would repeat. A 404 counts only for generation: many servers simply do not
    /// offer a model listing.
    /// </summary>
    private static bool IsFatal(string code, bool generation) =>
        code is PrimaryErrorCodes.ConnectFailed or PrimaryErrorCodes.ConnectTimeout or PrimaryErrorCodes.TlsRejected
        || code.StartsWith(PrimaryErrorCodes.RateLimited, StringComparison.Ordinal)
        || code.StartsWith(PrimaryErrorCodes.RedirectRefused, StringComparison.Ordinal)
        || code is "HTTP_STATUS_401" or "HTTP_STATUS_403"
        || (generation && code == "HTTP_STATUS_404");

    private static bool IsObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool MatchesAnswerSchema(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.EnumerateObject().Count() == 1
                && root.TryGetProperty("answer", out var answer)
                && answer.ValueKind == JsonValueKind.Number
                && answer.TryGetInt64(out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
