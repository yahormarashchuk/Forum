using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Forum.Core.Approval;
using Forum.Core.Compiler;
using Forum.Protocol;
using Microsoft.Extensions.AI;

namespace Forum.Slice.Tests;

internal sealed record SliceOutcome(
    CompileRequest Request,
    CompileResult Compile,
    ProjectionResult? Projection,
    string? Preview,
    PacketApproval? Approval,
    ApprovalJournal Journal,
    TimeSpan CompileWallTime);

/// <summary>The F04 path: compile → project → preview → approve, journaling each step. Shared by replay and live drivers.</summary>
internal static class SliceRun
{
    public static async Task<SliceOutcome> ExecuteAsync(IChatClient primary, CompileRequest request, CancellationToken cancellation)
    {
        var journal = ApprovalJournal.Empty;
        var at = SessionSlice.Now;
        var host = SessionSlice.Host;

        var started = TimeProvider.System.GetTimestamp();
        var compile = await new TaskCompiler(primary, TimeProvider.System).CompileAsync(request, cancellation);
        var wall = TimeProvider.System.GetElapsedTime(started);
        var exchange = compile.Exchange;
        journal = journal.Append(at, JournalEventKind.Compiled, host.TaskId, host.Revision, null, new Dictionary<string, string>
        {
            ["primary.model"] = exchange?.ModelId ?? "none",
            ["primary.requestDigest"] = exchange?.RequestDigest ?? "none",
            ["primary.requestBytes"] = Num(exchange?.RequestBytes),
            ["primary.responseDigest"] = exchange?.ResponseDigest ?? "none",
            ["primary.responseBytes"] = Num(exchange?.ResponseBytes),
            ["primary.inputTokens"] = Num(exchange?.InputTokens),
            ["primary.outputTokens"] = Num(exchange?.OutputTokens),
            ["primary.requirementsSent"] = Num(exchange?.RequirementsSent.Length),
            ["primary.catalogPathsSent"] = Num(exchange?.CatalogPathsSent.Length),
            ["compile.ready"] = compile.IsReady ? "true" : "false",
            ["compile.diagnostics"] = Codes(compile.Diagnostics),
            ["compile.missingFacts"] = Num(compile.MissingFacts.Length),
        });

        if (!compile.IsReady)
        {
            return new(request, compile, null, null, null, journal, wall);
        }

        var projection = PacketProjector.Project(compile, request, host);
        journal = journal.Append(at, JournalEventKind.Projected, host.TaskId, host.Revision, projection.Digest, new Dictionary<string, string>
        {
            ["packet.bytes"] = Num(projection.Bytes.Length),
            ["packet.inputFiles"] = Num(projection.Packet?.InputFiles.Count),
            ["packet.inputFileBytes"] = Num(projection.Packet?.InputFiles.Sum(f => f.Size)),
            ["packet.traceLinks"] = Num(projection.TraceLinks.Length),
            ["projection.ledgerText"] = projection.LedgerTextExported.IsEmpty ? "none" : string.Join(",", projection.LedgerTextExported.Select(r => r.Id.Value + "@" + r.Revision.ToString(CultureInfo.InvariantCulture))),
            ["projection.sealed"] = projection.IsSealed ? "true" : "false",
            ["projection.diagnostics"] = Codes(projection.Diagnostics),
        });
        if (!projection.IsSealed)
        {
            return new(request, compile, projection, null, null, journal, wall);
        }

        var bytes = projection.Bytes.AsSpan();
        var preview = PacketPreview.Render(bytes, request.Grant.Digest());
        journal = journal.Append(at, JournalEventKind.Previewed, host.TaskId, host.Revision, projection.Digest, new Dictionary<string, string>
        {
            ["preview.digest"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(preview))),
            ["grant.digest"] = request.Grant.Digest(),
        });

        var gate = ApprovalGate.Evaluate(bytes, request.Ledger, projection.TraceLinks, at);
        if (!gate.CanApprove)
        {
            journal = journal.Append(at, JournalEventKind.ApprovalRefused, host.TaskId, host.Revision, projection.Digest, new Dictionary<string, string>
            {
                ["gate.diagnostics"] = string.Join(",", gate.PacketDiagnostics.Select(d => d.Code).Concat(gate.LedgerDiagnostics.Select(d => d.Code))),
            });
            return new(request, compile, projection, preview, null, journal, wall);
        }

        var context = SessionSlice.Context(request.Grant);
        var approval = ApprovalGate.Approve(bytes, request.Ledger, projection.TraceLinks, context, "owner-synthetic", at);
        journal = journal.Append(at, JournalEventKind.Approved, host.TaskId, host.Revision, projection.Digest, new Dictionary<string, string>
        {
            ["approval.approver"] = approval.ApproverId,
            ["approval.traceLinksDigest"] = approval.Binding.TraceLinksDigest,
            ["approval.agent"] = approval.Binding.Agent.ToString(),
            ["approval.mode"] = approval.Binding.Mode.ToString(),
            ["approval.cliVersion"] = approval.Binding.CliVersion,
            ["approval.toolGrantsDigest"] = approval.Binding.ToolGrantsDigest,
            ["approval.nativeProfileDigest"] = approval.Binding.NativeProfileDigest,
            ["approval.usageMode"] = approval.Binding.UsageMode,
            ["approval.verifierRecipe"] = approval.Binding.VerifierRecipeId,
            ["approval.expiresAt"] = approval.Binding.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
            ["gate.warnings"] = string.Join(",", gate.LedgerDiagnostics.Select(d => d.Code)),
        });
        return new(request, compile, projection, preview, approval, journal, wall);
    }

    /// <summary>Every public string of the packet, for privacy assertions.</summary>
    public static string PacketText(ImmutableArray<byte> bytes) => Encoding.UTF8.GetString(bytes.AsSpan());

    private static string Num(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "none";

    private static string Codes(ImmutableArray<CompilerDiagnostic> diagnostics) =>
        diagnostics.IsEmpty ? "none" : string.Join(",", diagnostics.Select(d => d.Code + (d.Severity == DiagnosticSeverity.Warning ? "(warning)" : string.Empty)));
}
