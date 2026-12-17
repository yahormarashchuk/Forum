using System.Collections.Immutable;
using System.Text;
using Forum.Core.Chats;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Forum.Core.Primary;

/// <summary>
/// How a turn's assistant reply ended. <see cref="Code"/> is COMPLETED, CANCELLED, ALREADY_RECORDED or the
/// endpoint's error code. <see cref="DeliveryUnknown"/> means the endpoint may have generated (and billed) output that
/// is not recorded; Forum never re-sends on its own, so a new attempt is a visible regenerate with a new send ID.
/// </summary>
public sealed record TurnRunOutcome(
    MessageStatus Status,
    string Code,
    bool DeliveryUnknown,
    ChatFinishReason? FinishReason,
    long? InputTokens,
    long? OutputTokens,
    int OutputChars,
    double? FirstTokenMs,
    double TotalMs,
    ImmutableArray<SettingDecision> Decisions);

/// <summary>
/// Streams one primary call into a turn's assistant message (docs/LLM-INTEGRATION.md "Degradation policy" 6):
/// one call per persisted send ID, coalesced checkpoints, the visible text only (reasoning and other non-text
/// content are never stored), and a final status on every path. A duplicate send ID, or a reply that is already
/// final (including one recovered as partial after a restart), never starts inference again.
/// </summary>
public sealed class PrimaryTurnRunner(IChatStore store, TimeProvider time)
{
    private readonly IChatStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>Minimum time between checkpoints of streamed text.</summary>
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public async Task<TurnRunOutcome> RunAsync(IChatClient client, PrimaryRequestPlan plan, TurnResult turn, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(messages);
        var started = _time.GetTimestamp();
        if (turn.Duplicate || turn.Assistant.Status != MessageStatus.Streaming)
        {
            return new TurnRunOutcome(turn.Assistant.Status, "ALREADY_RECORDED", false, null, null, null, turn.Assistant.Content.Length, null, 0, plan.Decisions);
        }

        var id = turn.Assistant.Id;
        var text = new StringBuilder();
        var checkpointed = 0;
        var lastCheckpoint = started;
        double? firstToken = null;
        ChatFinishReason? finish = null;
        UsageDetails? usage = null;

        async Task<TurnRunOutcome> Finish(MessageStatus status, string code, bool deliveryUnknown)
        {
            // The final write must happen even when the caller's token is already cancelled.
            await _store.CompleteAsync(id, text.ToString(), status, CancellationToken.None).ConfigureAwait(false);
            return new TurnRunOutcome(status, code, deliveryUnknown, finish, usage?.InputTokenCount, usage?.OutputTokenCount, text.Length, firstToken, _time.GetElapsedTime(started).TotalMilliseconds, plan.Decisions);
        }

        if (plan.Profile is { } profile)
        {
            try
            {
                PrimaryContext.EnsureFits(profile, messages, plan.Options);
            }
            catch (ContextBudgetException e)
            {
                // Nothing was sent: the turn fails visibly instead of the endpoint truncating mandatory input.
                return await Finish(MessageStatus.Failed, e.Code, deliveryUnknown: false).ConfigureAwait(false);
            }
        }

        try
        {
            await foreach (var update in client.GetStreamingResponseAsync(messages, plan.Options, cancellationToken).ConfigureAwait(false))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent { Text: { Length: > 0 } delta }:
                            if (text.Length + delta.Length > ChatRules.MaxContentLength)
                            {
                                return await Finish(MessageStatus.Failed, PrimaryErrorCodes.ResponseTooLarge, deliveryUnknown: true).ConfigureAwait(false);
                            }

                            firstToken ??= _time.GetElapsedTime(started).TotalMilliseconds;
                            text.Append(delta);
                            break;
                        case UsageContent { Details: { } details }:
                            usage = details;
                            break;
                    }
                }

                finish = update.FinishReason ?? finish;
                if (text.Length > checkpointed && _time.GetElapsedTime(lastCheckpoint) >= CheckpointInterval)
                {
                    await _store.CheckpointAsync(id, text.ToString(), CancellationToken.None).ConfigureAwait(false);
                    checkpointed = text.Length;
                    lastCheckpoint = _time.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The user stopped the turn. Closing the stream cannot guarantee the endpoint stopped generating.
            return await Finish(MessageStatus.Cancelled, "CANCELLED", deliveryUnknown: true).ConfigureAwait(false);
        }
        catch (PrimaryEndpointException e)
        {
            return await Finish(MessageStatus.Failed, e.Code, deliveryUnknown: e.RequestSent).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Any other failure (a store or client fault, a deadline surfacing as a raw cancellation) still leaves a
            // final status, then propagates. Whether the endpoint generated is unknown.
            try
            {
                await Finish(MessageStatus.Failed, PrimaryErrorCodes.Unexpected, deliveryUnknown: true).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The original failure is the one to report.
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            throw;
        }

        return await Finish(MessageStatus.Completed, "COMPLETED", deliveryUnknown: false).ConfigureAwait(false);
    }
}
