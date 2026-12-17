using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Forum.Core.Primary;

/// <summary>Mandatory input does not fit the configured window; nothing was sent.</summary>
public sealed class ContextBudgetException : Exception
{
    public ContextBudgetException()
        : this(0, 0)
    {
    }

    public ContextBudgetException(string message)
        : base(message)
    {
    }

    public ContextBudgetException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public ContextBudgetException(int neededTokens, int availableTokens)
        : base("Primary context refused: CONTEXT_MANDATORY_EXCEEDS (" + neededTokens + " > " + availableTokens + " estimated tokens).")
    {
        NeededTokens = neededTokens;
        AvailableTokens = availableTokens;
    }

    public string Code { get; } = "CONTEXT_MANDATORY_EXCEEDS";

    public int NeededTokens { get; }

    public int AvailableTokens { get; }
}

/// <summary>The messages to send, with the estimate (shown separately from billed usage) and what history was left out.</summary>
public sealed record ContextPlan(ImmutableArray<ChatMessage> Messages, int EstimatedInputTokens, int InputBudget, int IncludedHistory, int OmittedHistory);

/// <summary>
/// Budgets input before a call (docs/LLM-INTEGRATION.md "Context and cost"): the window minus reserved output,
/// tool/schema overhead and a safety margin. Mandatory input is never trimmed; when it does not fit, nothing is sent.
/// History fills the rest, newest first, and keeps its order.
/// </summary>
public static class PrimaryContext
{
    /// <summary>Role and framing overhead counted for every message.</summary>
    public const int MessageOverheadTokens = 8;

    /// <summary>
    /// Conservative token estimate without the model's tokenizer: one token per three UTF-8 bytes. Common tokenizers
    /// average three to four bytes per token for English and code, so this overestimates rather than overflows.
    /// </summary>
    public static int Estimate(string? text) => text is null ? 0 : (Encoding.UTF8.GetByteCount(text) + 2) / 3;

    public static int Estimate(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return MessageOverheadTokens + Estimate(message.Text);
    }

    /// <summary>Tokens the request spends on tool declarations and a response schema.</summary>
    public static int Overhead(ChatOptions? options)
    {
        var total = 0;
        foreach (var tool in options?.Tools ?? [])
        {
            total += MessageOverheadTokens + Estimate(tool.Name) + Estimate(tool.Description) + (tool is AIFunctionDeclaration declaration ? Estimate(declaration.JsonSchema.GetRawText()) : 0);
        }

        if (options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
        {
            total += MessageOverheadTokens + Estimate(schema.GetRawText());
        }

        return total;
    }

    /// <summary>Input tokens available: window − reserved output − overhead − margin (5 %, at least 256).</summary>
    public static int InputBudget(PrimaryProfile profile, int overheadTokens)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var margin = Math.Max(256, profile.ContextTokens / 20);
        return Math.Max(0, profile.ContextTokens - profile.MaxOutputTokens - overheadTokens - margin);
    }

    /// <summary>
    /// Refuses a request whose messages, with tool/schema overhead, exceed the input budget: an endpoint such as
    /// Ollama truncates the head of an oversized prompt silently, which would drop mandatory context.
    /// </summary>
    /// <exception cref="ContextBudgetException">The messages do not fit.</exception>
    public static int EnsureFits(PrimaryProfile profile, IEnumerable<ChatMessage> messages, ChatOptions? options, double calibration = 1)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(messages);
        calibration = Math.Clamp(calibration, 1, 4);
        var overhead = (int)Math.Ceiling(Overhead(options) * calibration);
        var needed = (int)Math.Ceiling(messages.Sum(Estimate) * calibration);
        var budget = InputBudget(profile, overhead);
        return needed > budget ? throw new ContextBudgetException(needed, budget) : needed;
    }

    /// <summary>
    /// Raises the calibration factor when observed input usage exceeded the estimate (never lowers it; capped at 4).
    /// </summary>
    public static double Calibrate(double current, int estimatedTokens, long? observedInputTokens)
    {
        if (observedInputTokens is not { } observed || estimatedTokens <= 0)
        {
            return current;
        }

        return Math.Clamp(Math.Max(current, (double)observed / estimatedTokens), 1, 4);
    }

    /// <summary>
    /// Leading mandatory messages, then as much history as fits (newest first, kept in order), then the turn.
    /// </summary>
    /// <exception cref="ContextBudgetException">The mandatory messages alone exceed the budget.</exception>
    public static ContextPlan Build(PrimaryProfile profile, IReadOnlyList<ChatMessage> mandatory, IReadOnlyList<ChatMessage> history, ChatMessage turn, ChatOptions? options = null, double calibration = 1)
    {
        ArgumentNullException.ThrowIfNull(mandatory);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(turn);
        calibration = Math.Clamp(calibration, 1, 4);
        int Cost(ChatMessage m) => (int)Math.Ceiling(Estimate(m) * calibration);

        var budget = InputBudget(profile, (int)Math.Ceiling(Overhead(options) * calibration));
        var needed = mandatory.Sum(Cost) + Cost(turn);
        if (needed > budget)
        {
            throw new ContextBudgetException(needed, budget);
        }

        var used = needed;
        var kept = new List<ChatMessage>();
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var cost = Cost(history[i]);
            if (used + cost > budget)
            {
                break;
            }

            used += cost;
            kept.Add(history[i]);
        }

        kept.Reverse();
        return new ContextPlan([.. mandatory, .. kept, turn], used, budget, kept.Count, history.Count - kept.Count);
    }

    internal static string SchemaText(JsonElement schema) => schema.GetRawText();
}
