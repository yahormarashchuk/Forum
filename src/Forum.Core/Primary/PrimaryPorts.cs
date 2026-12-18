using System.Collections.Immutable;
using System.Net;

namespace Forum.Core.Primary;

/// <summary>
/// A primary endpoint failure with a stable code. It derives from <see cref="HttpRequestException"/> so callers that
/// handle transport failures keep working. The message holds the code and status only: never headers, body text,
/// prompt or answer.
/// </summary>
public sealed class PrimaryEndpointException : HttpRequestException
{
    public PrimaryEndpointException()
        : this("PRIMARY_FAILED")
    {
    }

    public PrimaryEndpointException(string code)
        : this(code, requestSent: true)
    {
    }

    public PrimaryEndpointException(string code, Exception inner)
        : this(code, requestSent: true, inner: inner)
    {
    }

    public PrimaryEndpointException(string code, bool requestSent, HttpStatusCode? status = null, TimeSpan? retryAfter = null, Exception? inner = null)
        : base("Primary endpoint failure: " + code + (status is { } s ? " (HTTP " + (int)s + ")" : "") + ".", inner, status)
    {
        Code = code;
        RequestSent = requestSent;
        RetryAfter = retryAfter;
    }

    public string Code { get; }

    /// <summary>
    /// False only when the failure is certain to precede delivery (connection or TLS refused, profile refusal). When
    /// true, the endpoint may have started or finished generating: a new attempt must be explicit and visible.
    /// </summary>
    public bool RequestSent { get; }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>Stable codes of <see cref="PrimaryEndpointException"/>.</summary>
public static class PrimaryErrorCodes
{
    public const string ConnectFailed = "CONNECT_FAILED";
    public const string ConnectTimeout = "CONNECT_TIMEOUT";
    public const string TlsRejected = "TLS_REJECTED";
    public const string RedirectRefused = "REDIRECT_REFUSED";
    public const string RateLimited = "RATE_LIMITED";
    public const string HttpStatus = "HTTP_STATUS";
    public const string FirstByteTimeout = "FIRST_BYTE_TIMEOUT";
    public const string IdleTimeout = "IDLE_TIMEOUT";
    public const string TotalTimeout = "TOTAL_TIMEOUT";
    public const string MalformedResponse = "MALFORMED_RESPONSE";
    public const string StreamTruncated = "STREAM_TRUNCATED";
    public const string ResponseTooLarge = "RESPONSE_TOO_LARGE";
    public const string ProviderError = "PROVIDER_ERROR";
    public const string ContentUnsupported = "CONTENT_UNSUPPORTED";
    public const string SecretMissing = "SECRET_MISSING";
    public const string ConnectionLost = "CONNECTION_LOST";

    public const string EndpointInvalid = "ENDPOINT_INVALID";

    public const string Unexpected = "UNEXPECTED";
}

/// <summary>Kinds of request the adapters make.</summary>
public enum PrimaryCallKind
{
    Generate = 1,
    Stream = 2,
    ListModels = 3,
    ServerVersion = 4,
}

/// <summary>
/// Timing and outcome of one endpoint call, for performance evidence and diagnostics. It carries no prompt, answer,
/// reasoning or header value.
/// </summary>
public sealed record PrimaryCallRecord(
    string Destination,
    PrimaryTransport Transport,
    string Model,
    PrimaryCallKind Kind,
    double? ConnectMs,
    double? FirstByteMs,
    double? FirstTokenMs,
    double? DrainMs,
    double TotalMs,
    string Outcome,
    int? Status,
    int OutputChars,
    int DroppedReasoningChars);

/// <summary>Receives <see cref="PrimaryCallRecord"/>s. Implementations must not block.</summary>
public interface IPrimaryTelemetry
{
    void Record(PrimaryCallRecord record);
}

/// <summary>OS vault for endpoint secrets. Profiles and the database hold only the reference.</summary>
public interface ISecretVault
{
    string? Read(string reference);

    void Write(string reference, string secret);

    bool Delete(string reference);
}

/// <summary>Durable profile registry and capability cache (Forum.Platform implements it on the private database).</summary>
public interface IPrimaryProfileStore
{
    /// <summary>Validates and stores a profile. A new profile needs <paramref name="expectedVersion"/> 0.</summary>
    Task<StoredProfile> SaveProfileAsync(PrimaryProfile profile, long expectedVersion, CancellationToken cancellationToken = default);

    Task<StoredProfile?> GetProfileAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ImmutableArray<StoredProfile>> ListProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes a profile and its cached capability reports.</summary>
    Task<bool> DeleteProfileAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Caches a probe report for the profile version it was made with; PROFILE_CHANGED when the profile was edited
    /// since (a report for the old definition must not describe the new one).
    /// </summary>
    Task SaveCapabilitiesAsync(Guid profileId, string expectedFingerprint, CapabilityReport report, CancellationToken cancellationToken = default);

    /// <summary>The newest report under <paramref name="cacheKey"/> that is still fresh at <paramref name="now"/>.</summary>
    Task<CapabilityReport?> GetCapabilitiesAsync(Guid profileId, string cacheKey, DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>A stored profile, its optimistic-concurrency version and fingerprint.</summary>
public sealed record StoredProfile(PrimaryProfile Profile, long Version, string Fingerprint, DateTimeOffset UpdatedAt);
