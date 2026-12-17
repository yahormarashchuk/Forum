using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forum.Worker.Native;
using Forum.Worker.Staging;
using Forum.Worker.Verifier;

namespace Forum.Worker.Hosting;

/// <summary>
/// Fixed Worker protocol <c>forum-worker/0.1</c>. The host writes one JSON request line to stdin, then may write
/// the line <c>cancel</c>; closing stdin also cancels. The Worker writes JSON event lines to stdout. The request
/// selects a closed recipe and supplies staged bytes; it can name no executable, argument or host path.
/// </summary>
internal static class WorkerProtocol
{
    public const string Version = "forum-worker/0.1";
    public const int MaxRequestBytes = 64 << 20;
    public const int MaxTimeoutSeconds = 1800;
    public const int DefaultTimeoutSeconds = 300;
    public const int MaxListedChanges = 500;
    public const int OutputTailBytes = 8 << 10;

    public static WorkerRequestDto? Parse(string line, out string? error)
    {
        error = null;
        WorkerRequestDto? request;
        try
        {
            request = JsonSerializer.Deserialize(line, WorkerJsonContext.Default.WorkerRequestDto);
        }
        catch (JsonException)
        {
            error = "REQUEST_MALFORMED";
            return null;
        }

        error = request switch
        {
            null => "REQUEST_MALFORMED",
            { Protocol: not Version } => "PROTOCOL_UNSUPPORTED",
            { Operation: not "verify" } => "OPERATION_UNSUPPORTED",
            { Recipe: not OfflineBuildRecipe.Id } => "RECIPE_UNSUPPORTED",
            { Nonce.Length: < 16 } => "NONCE_MISSING",
            { TimeoutSeconds: < 1 or > MaxTimeoutSeconds } => "TIMEOUT_OUT_OF_RANGE",
            { Sources.IsDefault: true } => "REQUEST_MALFORMED",
            { } r when r.Sources.Any(s => s is null) || (r.Feed is { } feed && feed.Any(f => f is null)) => "REQUEST_MALFORMED",
            { } r when !AttemptWorkspace.IsValidAttemptId(r.AttemptId) => "ATTEMPT_ID_INVALID",
            _ => null,
        };
        return error is null ? request : null;
    }

    public static VerifierRequest ToVerifier(WorkerRequestDto request) =>
        new(
            request.AttemptId,
            request.Project,
            [.. request.Sources.Select(s => File(OfflineBuildRecipe.SourceArea, s))],
            [.. (request.Feed ?? []).Select(s => File(OfflineBuildRecipe.ToolsArea, s))],
            VerifierLimits.Default with { Timeout = TimeSpan.FromSeconds(request.TimeoutSeconds ?? DefaultTimeoutSeconds) });

    public static string NonceDigest(string nonce) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("forum-worker-nonce-v1\n" + nonce)));

    public static ResultEventDto Result(long sequence, string attemptId, VerifierResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var launch = result.Launch;
        var changes = result.Snapshot?.Changes ?? [];
        return new ResultEventDto
        {
            Sequence = sequence,
            AttemptId = attemptId,
            Recipe = result.Recipe,
            Status = result.Status,
            FailureCode = result.FailureCode,
            ExitCode = launch?.ExitCode,
            ProcessId = launch?.ProcessId,
            AssignedAtCreation = launch?.AssignedAtCreation,
            Violations = launch?.Violations ?? [],
            Token = launch?.Token is { } token
                ? new TokenDto(token.IsAppContainer, token.IsLessPrivilegedAppContainer, token.AppContainerSid, token.Capabilities, token.IntegrityLevel)
                : null,
            Processes = launch is null ? null : new ProcessesDto(launch.ProcessesAtMainExit, launch.TotalProcesses, launch.RemainingAfterTeardown),
            Output = launch is null ? null : new OutputDto(launch.Stdout.Length, launch.StdoutTruncated, Tail(launch.Stdout), launch.Stderr.Length, launch.StderrTruncated, Tail(launch.Stderr)),
            Manifest = result.Manifest is { } manifest
                ? new ManifestDto(manifest.Digest, [.. manifest.Entries.Select(e => new EntryDto(e.Area, e.Path, e.Size, e.Digest))], manifest.AreaSddl)
                : null,
            Snapshot = result.Snapshot is { } snapshot
                ? new SnapshotDto(
                    snapshot.Clean,
                    snapshot.Files.Length,
                    [.. snapshot.Issues.Select(i => new IssueDto(i.Kind.ToString(), i.Area, i.Path))],
                    changes.Length,
                    [.. changes.Take(MaxListedChanges).Select(c => new ChangeDto(c.Kind.ToString(), c.Area, c.Path, c.Size, c.Digest))])
                : null,
            Cleanup = result.Cleanup is { } cleanup
                ? new CleanupDto(cleanup.Removed, cleanup.Quarantined, cleanup.Attempts, cleanup.RemainingEntries, cleanup.LastError, cleanup.ProfileDeleteResult)
                : null,
            Spans = result.Spans is { } spans
                ? new SpansDto(spans.Staging.TotalMilliseconds, spans.JobLaunch.TotalMilliseconds, spans.StartupToFirstOutput?.TotalMilliseconds,
                    spans.Run.TotalMilliseconds, spans.ProcessExit.TotalMilliseconds, spans.Cleanup.TotalMilliseconds)
                : null,
            DotnetDigest = result.DotnetDigest,
        };
    }

    private static StagedFile File(string area, FileDto file)
    {
        byte[] content;
        try
        {
            content = Convert.FromBase64String(file.Content);
        }
        catch (FormatException)
        {
            throw new StagingException("CONTENT_NOT_BASE64", file.Path);
        }

        return new StagedFile(area, file.Path, content, file.Digest);
    }

    private static string Tail(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - OutputTailBytes)));
}

internal sealed record FileDto(string Path, string Digest, string Content);

internal sealed record WorkerRequestDto
{
    public required string Protocol { get; init; }

    public required string AttemptId { get; init; }

    public required string Nonce { get; init; }

    public required string Operation { get; init; }

    public required string Recipe { get; init; }

    public required string Project { get; init; }

    public required ImmutableArray<FileDto> Sources { get; init; }

    /// <summary>Optional staged packages; absent means an empty feed.</summary>
    public ImmutableArray<FileDto>? Feed { get; init; }

    /// <summary>Optional wall-clock bound; absent means <see cref="WorkerProtocol.DefaultTimeoutSeconds"/>.</summary>
    public int? TimeoutSeconds { get; init; }
}

internal sealed record AcceptedEventDto(long Sequence, string AttemptId, string NonceDigest, string Protocol)
{
    [JsonPropertyOrder(-1)]
    public string Event { get; init; } = "accepted";
}

internal sealed record StartedEventDto(long Sequence, string AttemptId, int ProcessId)
{
    [JsonPropertyOrder(-1)]
    public string Event { get; init; } = "started";
}

internal sealed record ErrorEventDto(long Sequence, string? AttemptId, string Code, string? Detail = null)
{
    [JsonPropertyOrder(-1)]
    public string Event { get; init; } = "error";
}

internal sealed record TokenDto(bool IsAppContainer, bool? IsLessPrivilegedAppContainer, string? AppContainerSid, ImmutableArray<string> Capabilities, string IntegrityLevel);

internal sealed record ProcessesDto(uint AtMainExit, uint Total, uint RemainingAfterTeardown);

internal sealed record OutputDto(int StdoutBytes, bool StdoutTruncated, string StdoutTail, int StderrBytes, bool StderrTruncated, string StderrTail);

internal sealed record EntryDto(string Area, string Path, long Size, string Digest);

internal sealed record ManifestDto(string Digest, ImmutableArray<EntryDto> Entries, ImmutableSortedDictionary<string, string> AreaSddl);

internal sealed record IssueDto(string Kind, string Area, string Path);

internal sealed record ChangeDto(string Kind, string Area, string Path, long? Size, string? Digest);

internal sealed record SnapshotDto(bool Clean, int FileCount, ImmutableArray<IssueDto> Issues, int ChangeCount, ImmutableArray<ChangeDto> Changes);

internal sealed record CleanupDto(bool Removed, bool Quarantined, int Attempts, int RemainingEntries, string? LastError, int? ProfileDeleteResult);

internal sealed record SpansDto(double StagingMs, double JobLaunchMs, double? StartupToFirstOutputMs, double RunMs, double ProcessExitMs, double CleanupMs);

internal sealed record ResultEventDto
{
    [JsonPropertyOrder(-1)]
    public string Event { get; init; } = "result";

    public required long Sequence { get; init; }

    public required string AttemptId { get; init; }

    public required string Recipe { get; init; }

    public required string Status { get; init; }

    public string? FailureCode { get; init; }

    public uint? ExitCode { get; init; }

    public int? ProcessId { get; init; }

    public bool? AssignedAtCreation { get; init; }

    public ImmutableArray<string> Violations { get; init; } = [];

    public TokenDto? Token { get; init; }

    public ProcessesDto? Processes { get; init; }

    public OutputDto? Output { get; init; }

    public ManifestDto? Manifest { get; init; }

    public SnapshotDto? Snapshot { get; init; }

    public CleanupDto? Cleanup { get; init; }

    public SpansDto? Spans { get; init; }

    public string? DotnetDigest { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(WorkerRequestDto))]
[JsonSerializable(typeof(AcceptedEventDto))]
[JsonSerializable(typeof(StartedEventDto))]
[JsonSerializable(typeof(ErrorEventDto))]
[JsonSerializable(typeof(ResultEventDto))]
internal sealed partial class WorkerJsonContext : JsonSerializerContext;
