using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Forum.Core.Primary;

/// <summary>How a structured value was requested.</summary>
public enum StructuredMode
{
    /// <summary>The server's schema-constrained output.</summary>
    Schema = 1,

    /// <summary>JSON mode; the schema is stated in the prompt.</summary>
    Json = 2,

    /// <summary>No output constraint; the schema is stated in the prompt and the answer parsed strictly.</summary>
    Prompted = 3,
}

/// <summary>The result of parsing one answer: a value, or diagnostics (codes and JSON paths, no answer text).</summary>
public sealed record StructuredParse<T>(T? Value, ImmutableArray<string> Diagnostics)
    where T : class;

/// <summary>Constructors for <see cref="StructuredParse{T}"/>.</summary>
public static class StructuredParse
{
    public static StructuredParse<T> Valid<T>(T value)
        where T : class => new(value, []);

    public static StructuredParse<T> Invalid<T>(params string[] diagnostics)
        where T : class => new(null, [.. diagnostics]);
}

/// <summary>
/// A valid value, or a hand-editable draft: the last raw answer with the diagnostics that rejected it. Chat stays
/// usable either way.
/// </summary>
public sealed record StructuredOutcome<T>(T? Value, string? Draft, ImmutableArray<string> Diagnostics, int Calls, StructuredMode Mode, ImmutableArray<SettingDecision> Decisions)
    where T : class
{
    public bool IsValid => Value is not null;
}

/// <summary>
/// Structured requests under docs/LLM-INTEGRATION.md "Degradation policy" 1: the verified schema subset when it
/// works, otherwise JSON mode or a prompted schema; strict parsing and validation; exactly one bounded repair with
/// the diagnostics; then a draft. At most two calls, whatever the endpoint returns.
/// </summary>
public static class StructuredReply
{
    public const int MaxCalls = 2;

    public const int MaxAnswerChars = 1 << 20;

    public const int MaxRepairEchoChars = 64 * 1024;

    public const int MaxDiagnostics = 20;

    public static async Task<StructuredOutcome<T>> RequestAsync<T>(
        IChatClient client,
        FrozenProfile profile,
        CapabilityReport? capabilities,
        IReadOnlyList<ChatMessage> messages,
        JsonElement schema,
        string schemaName,
        Func<string, StructuredParse<T>> parse,
        CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(parse);
        var plan = PrimaryRequestPlan.Create(profile, capabilities, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, schemaName) });
        var mode = plan.Options.ResponseFormat switch
        {
            ChatResponseFormatJson { Schema: not null } => StructuredMode.Schema,
            ChatResponseFormatJson => StructuredMode.Json,
            _ => StructuredMode.Prompted,
        };

        var conversation = new List<ChatMessage>(messages);
        if (mode != StructuredMode.Schema)
        {
            conversation.Add(new ChatMessage(ChatRole.System, "Answer with exactly one JSON value that matches this JSON schema, and nothing else:\n" + PrimaryContext.SchemaText(schema)));
        }

        // Mandatory input must fit before anything is sent (throws ContextBudgetException otherwise).
        PrimaryContext.EnsureFits(profile.Profile, conversation, plan.Options);
        string answer = string.Empty;
        var diagnostics = ImmutableArray<string>.Empty;
        for (var call = 1; call <= MaxCalls; call++)
        {
            var response = await client.GetResponseAsync(conversation, plan.Options, cancellationToken).ConfigureAwait(false);
            answer = response.Text ?? string.Empty;
            var parsed = answer.Length > MaxAnswerChars ? StructuredParse.Invalid<T>("ANSWER_TOO_LARGE") : parse(answer);
            if (parsed.Value is { } value)
            {
                return new StructuredOutcome<T>(value, null, [], call, mode, plan.Decisions);
            }

            diagnostics = [.. parsed.Diagnostics.Take(MaxDiagnostics)];
            if (diagnostics.IsEmpty)
            {
                diagnostics = ["INVALID"];
            }

            if (call == MaxCalls || Repair(profile.Profile, conversation, plan.Options, answer, diagnostics) is not { } repair)
            {
                // No room for a repair inside the context window: keep the draft rather than send a truncated prompt.
                return new StructuredOutcome<T>(null, answer, diagnostics, call, mode, plan.Decisions);
            }

            conversation.AddRange(repair);
        }

        return new StructuredOutcome<T>(null, answer, diagnostics, MaxCalls, mode, plan.Decisions);
    }

    /// <summary>
    /// The repair turn: the previous answer (echo capped, then shortened further until the request fits the input
    /// budget) and the diagnostics. Null when even an empty echo does not fit.
    /// </summary>
    private static ChatMessage[]? Repair(PrimaryProfile profile, List<ChatMessage> conversation, ChatOptions options, string answer, ImmutableArray<string> diagnostics)
    {
        var instruction = new ChatMessage(ChatRole.User, "The previous answer did not match the required JSON schema. Problems: " + string.Join("; ", diagnostics) + ". Return only one corrected JSON value that matches the schema, with no other text.");
        foreach (var cap in new[] { MaxRepairEchoChars, 16 * 1024, 4 * 1024, 1024, 0 })
        {
            var echo = new ChatMessage(ChatRole.Assistant, Cut(answer, cap));
            ChatMessage[] repair = [echo, instruction];
            try
            {
                PrimaryContext.EnsureFits(profile, [.. conversation, .. repair], options);
                return repair;
            }
            catch (ContextBudgetException)
            {
            }
        }

        return null;
    }

    /// <summary>At most <paramref name="cap"/> characters, never splitting a surrogate pair.</summary>
    private static string Cut(string text, int cap)
    {
        if (text.Length <= cap)
        {
            return text;
        }

        return text[..(cap > 0 && char.IsHighSurrogate(text[cap - 1]) ? cap - 1 : cap)];
    }

    /// <summary>
    /// Strict parse: exactly one JSON value (no comments, trailing commas or trailing text), then
    /// <paramref name="typeInfo"/> (whose options decide unmapped-member and nullability strictness), then
    /// <paramref name="validate"/>.
    /// </summary>
    public static StructuredParse<T> Strict<T>(string text, JsonTypeInfo<T> typeInfo, Func<T, IEnumerable<string>>? validate = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        try
        {
            using (JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 64 }))
            {
            }
        }
        catch (JsonException e)
        {
            return StructuredParse.Invalid<T>("NOT_ONE_JSON_VALUE at line " + (e.LineNumber + 1) + ", byte " + (e.BytePositionInLine + 1));
        }

        T? value;
        try
        {
            value = JsonSerializer.Deserialize(text, typeInfo);
        }
        catch (JsonException e)
        {
            return StructuredParse.Invalid<T>("SCHEMA_MISMATCH at " + (e.Path ?? "$"));
        }

        if (value is null)
        {
            return StructuredParse.Invalid<T>("SCHEMA_MISMATCH at $");
        }

        var problems = validate?.Invoke(value).ToArray() ?? [];
        return problems.Length == 0 ? StructuredParse.Valid(value) : StructuredParse.Invalid<T>(problems);
    }
}
