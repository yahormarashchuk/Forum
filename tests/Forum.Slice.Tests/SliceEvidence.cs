using System.Globalization;

namespace Forum.Slice.Tests;

/// <summary>Writes packet, preview, journal and a summary for one slice run when FORUM_EVIDENCE_DIR is set.</summary>
internal static class SliceEvidence
{
    public static void WriteIfRequested(string driver, string @case, SliceOutcome outcome)
    {
        if (Environment.GetEnvironmentVariable("FORUM_EVIDENCE_DIR") is not { Length: > 0 } dir)
        {
            return;
        }

        Directory.CreateDirectory(dir);
        var stem = Path.Combine(dir, $"f04-{@case}");
        File.WriteAllText(stem + ".journal.jsonl", outcome.Journal.ToJsonLines());
        if (outcome.Preview is not null)
        {
            File.WriteAllText(stem + ".preview.md", outcome.Preview);
            File.WriteAllBytes(stem + ".packet.json", [.. outcome.Projection!.Bytes]);
        }

        var exchange = outcome.Compile.Exchange;
        File.WriteAllText(stem + $".{driver}.summary.txt", string.Create(CultureInfo.InvariantCulture, $"""
            driver {driver}
            case {@case}
            model {exchange?.ModelId}
            inputTokens {exchange?.InputTokens}
            outputTokens {exchange?.OutputTokens}
            primaryLatencyMs {exchange?.Latency.TotalMilliseconds:F1}
            compileWallMs {outcome.CompileWallTime.TotalMilliseconds:F1}
            requestBytes {exchange?.RequestBytes}
            responseBytes {exchange?.ResponseBytes}
            ready {outcome.Compile.IsReady}
            sealed {outcome.Projection?.IsSealed}
            packetBytes {outcome.Projection?.Bytes.Length}
            approved {outcome.Approval is not null}
            compileDiagnostics {string.Join(",", outcome.Compile.Diagnostics.Select(d => d.Code))}
            projectionDiagnostics {string.Join(",", outcome.Projection?.Diagnostics.Select(d => d.Code) ?? [])}

            """));
    }
}
