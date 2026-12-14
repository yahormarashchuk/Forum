using System.Globalization;
using System.Text;
using Forum.Protocol;

namespace Forum.Core.Compiler;

/// <summary>
/// The human review of exactly what will be sent: purpose, destination, every file with its size and digest,
/// permitted changes, criteria, budgets and the packet digest. Rendered from the decoded packet bytes, so the
/// user sees the same representation that is serialized (docs/TASK-COMPILER.md pass 11).
/// </summary>
public static class PacketPreview
{
    /// <summary>The wire name of an enum value, as serialized in the packet.</summary>
    private static string Wire<T>(T value)
        where T : struct, Enum =>
        typeof(T).GetField(value.ToString())?.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute), false)
            .OfType<System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute>().FirstOrDefault()?.Name ?? value.ToString();

    public static string Render(ReadOnlySpan<byte> packetBytes, string toolGrantsDigest)
    {
        var parsed = PacketCodec.Decode(packetBytes);
        if (parsed.Packet is null)
        {
            throw new ArgumentException("Only valid canonical packets can be previewed.", nameof(packetBytes));
        }

        var p = parsed.Packet;
        var text = new StringBuilder();
        void Line(string value) => text.Append(value).Append('\n');

        Line($"# Packet {p.TaskId} revision {p.Revision.ToString(CultureInfo.InvariantCulture)}");
        Line("");
        Line($"- Destination: {Wire(p.Destination.Agent)}, {Wire(p.Destination.Mode)}");
        Line($"- Category: {Wire(p.Category)}");
        Line($"- Packet digest: {parsed.Digest} ({packetBytes.Length.ToString(CultureInfo.InvariantCulture)} bytes)");
        Line($"- Tool grants digest: {toolGrantsDigest}");
        Line($"- Build recipe: {p.BuildRecipeId}");
        Line($"- Budgets: {p.Budgets.MaxResultBytes.ToString(CultureInfo.InvariantCulture)} result bytes, {p.Budgets.MaxResultFiles.ToString(CultureInfo.InvariantCulture)} files, {p.Budgets.MaxDurationSeconds.ToString(CultureInfo.InvariantCulture)} s");
        Line($"- Expires: {p.ExpiresAt}");
        Line("");
        Line("## Purpose");
        Line("");
        Line("Objective: " + p.Objective);
        Line("");
        Line("Authorized purpose: " + p.AuthorizedPurpose);
        Line("");
        Line("## Constraints");
        Line("");
        foreach (var c in p.Constraints)
        {
            Line("- " + c);
        }

        Line("");
        Line("## Requirements");
        Line("");
        foreach (var r in p.Requirements)
        {
            Line($"- {r.Id} ({Wire(r.Kind)}): {r.Statement}");
        }

        Line("");
        Line("## Interfaces");
        Line("");
        foreach (var i in p.Interfaces)
        {
            Line($"- {i.Name} v{i.Version} from {i.Source}");
        }

        Line("");
        Line("## Files sent");
        Line("");
        foreach (var f in p.InputFiles)
        {
            Line($"- {f.Path}, {f.Size.ToString(CultureInfo.InvariantCulture)} bytes, {f.Digest}");
        }

        Line("");
        Line("## Permitted changes");
        Line("");
        foreach (var c in p.PermittedChanges)
        {
            Line($"- {Wire(c.Operation)} {c.Path}");
        }

        Line("");
        Line("## Acceptance criteria");
        Line("");
        foreach (var c in p.Criteria)
        {
            Line($"- {c.Id}");
            Line("  - Given: " + c.Given);
            Line("  - When: " + c.When);
            Line("  - Then: " + c.Then);
            Line("  - Evidence: " + string.Join(", ", c.Evidence.Select(Wire)));
        }

        Line("");
        Line("## Completion");
        Line("");
        Line(p.Completion);
        return text.ToString();
    }
}
