using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Forum.Core.Compiler;

public enum JournalEventKind
{
    Compiled,
    Projected,
    Previewed,
    Approved,
    ApprovalRefused,
    DispatchChecked,
    Invalidated,
}

/// <summary>
/// One private journal record. Holds digests, sizes, token counts and diagnostic codes only, never packet or
/// prompt content. <see cref="Hash"/> chains each entry to the previous one so later edits are detectable.
/// </summary>
public sealed record JournalEntry(
    long Sequence,
    DateTimeOffset At,
    JournalEventKind Kind,
    string TaskId,
    int Revision,
    string? PacketDigest,
    ImmutableSortedDictionary<string, string> Facts,
    string PreviousHash,
    string Hash);

/// <summary>Append-only, hash-chained record of compilation, review and approval decisions (F04 approval journal).</summary>
public sealed class ApprovalJournal
{
    public const string Genesis = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private ApprovalJournal(ImmutableList<JournalEntry> entries) => Entries = entries;

    public static ApprovalJournal Empty { get; } = new([]);

    public ImmutableList<JournalEntry> Entries { get; }

    public ApprovalJournal Append(DateTimeOffset at, JournalEventKind kind, string taskId, int revision, string? packetDigest, IEnumerable<KeyValuePair<string, string>> facts)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        ArgumentNullException.ThrowIfNull(facts);
        var previous = Entries.IsEmpty ? Genesis : Entries[^1].Hash;
        if (!Entries.IsEmpty && at < Entries[^1].At)
        {
            throw new ArgumentOutOfRangeException(nameof(at), "Journal time must not go backwards.");
        }

        var sequence = Entries.Count + 1L;
        var sorted = facts.ToImmutableSortedDictionary(StringComparer.Ordinal);
        var hash = HashOf(sequence, at, kind, taskId, revision, packetDigest, sorted, previous);
        return new(Entries.Add(new(sequence, at, kind, taskId, revision, packetDigest, sorted, previous, hash)));
    }

    /// <summary>True when every entry's hash and back-link are intact.</summary>
    public bool Verify()
    {
        var previous = Genesis;
        for (var i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            if (e.Sequence != i + 1 || e.PreviousHash != previous
                || e.Hash != HashOf(e.Sequence, e.At, e.Kind, e.TaskId, e.Revision, e.PacketDigest, e.Facts, e.PreviousHash))
            {
                return false;
            }

            previous = e.Hash;
        }

        return true;
    }

    /// <summary>One JSON object per line, in sequence order.</summary>
    public string ToJsonLines()
    {
        var text = new StringBuilder();
        foreach (var e in Entries)
        {
            text.Append(Canonical(e.Sequence, e.At, e.Kind, e.TaskId, e.Revision, e.PacketDigest, e.Facts, e.PreviousHash, e.Hash)).Append('\n');
        }

        return text.ToString();
    }

    private static string HashOf(long sequence, DateTimeOffset at, JournalEventKind kind, string taskId, int revision, string? digest, ImmutableSortedDictionary<string, string> facts, string previous) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(sequence, at, kind, taskId, revision, digest, facts, previous, null))));

    private static string Canonical(long sequence, DateTimeOffset at, JournalEventKind kind, string taskId, int revision, string? digest, ImmutableSortedDictionary<string, string> facts, string previous, string? hash)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("seq", sequence);
            json.WriteString("at", at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
            json.WriteString("kind", kind.ToString());
            json.WriteString("taskId", taskId);
            json.WriteNumber("revision", revision);
            if (digest is not null)
            {
                json.WriteString("packetDigest", digest);
            }

            json.WriteStartObject("facts");
            foreach (var (key, value) in facts)
            {
                json.WriteString(key, value);
            }

            json.WriteEndObject();
            json.WriteString("previous", previous);
            if (hash is not null)
            {
                json.WriteString("hash", hash);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
