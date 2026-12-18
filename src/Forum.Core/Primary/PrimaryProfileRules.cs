using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Forum.Core.Primary;

/// <summary>Refusal of a primary profile, with a stable code.</summary>
public sealed class PrimaryProfileException : Exception
{
    public PrimaryProfileException()
        : this("PROFILE_INVALID")
    {
    }

    public PrimaryProfileException(string code)
        : base("Primary profile refused: " + code + ".") => Code = code;

    public PrimaryProfileException(string code, Exception inner)
        : base("Primary profile refused: " + code + ".", inner) => Code = code;

    public string Code { get; }
}

/// <summary>
/// Validation of a primary profile (docs/LLM-INTEGRATION.md "Degradation policy" 5). TLS everywhere except loopback,
/// plain HTTP on a private address only as an explicit decision, no secret over plain HTTP off loopback, no
/// credentials or query in the URI and authentication only through an allow-listed header.
/// </summary>
public static class PrimaryProfileRules
{
    public const int MaxNameLength = 80;

    public const int MaxModelLength = 200;

    public const int MinContextTokens = 256;

    public const int MaxContextTokens = 10_000_000;

    /// <summary>Headers that may carry an endpoint secret. Anything else is refused rather than forwarded.</summary>
    public static ImmutableArray<string> AllowedAuthHeaders { get; } = ["Authorization", "X-Api-Key", "Api-Key"];

    /// <summary>Returns the profile with a normalized base URI and empty collections, or throws a coded refusal.</summary>
    public static PrimaryProfile Validate(PrimaryProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > MaxNameLength || profile.Name.Any(char.IsControl))
        {
            throw new PrimaryProfileException("NAME_INVALID");
        }

        if (!Enum.IsDefined(profile.Transport))
        {
            throw new PrimaryProfileException("TRANSPORT_INVALID");
        }

        var baseUri = BaseUri(profile.BaseUri);
        var locality = LocalityOf(baseUri);
        if (baseUri.Scheme == Uri.UriSchemeHttp && locality != EndpointLocality.Loopback && !(locality == EndpointLocality.Lan && profile.AllowLanHttp))
        {
            throw new PrimaryProfileException("ENDPOINT_INSECURE");
        }

        Path(baseUri, profile.ChatPath);
        if (profile.ModelsPath is not null)
        {
            Path(baseUri, profile.ModelsPath);
        }

        if (string.IsNullOrWhiteSpace(profile.Model) || profile.Model.Length > MaxModelLength || profile.Model.Any(char.IsControl))
        {
            throw new PrimaryProfileException("MODEL_INVALID");
        }

        if (profile.ContextTokens is < MinContextTokens or > MaxContextTokens || profile.MaxOutputTokens < 1 || profile.MaxOutputTokens > profile.ContextTokens / 2)
        {
            throw new PrimaryProfileException("LIMIT_INVALID");
        }

        if (profile.Auth is { } auth)
        {
            if (!AllowedAuthHeaders.Contains(auth.HeaderName, StringComparer.OrdinalIgnoreCase))
            {
                throw new PrimaryProfileException("AUTH_HEADER_NOT_ALLOWED");
            }

            if (!Token(auth.SecretReference, 128) || (auth.Scheme is not null && !Token(auth.Scheme, 32)))
            {
                throw new PrimaryProfileException("AUTH_INVALID");
            }

            if (baseUri.Scheme == Uri.UriSchemeHttp && locality != EndpointLocality.Loopback)
            {
                throw new PrimaryProfileException("AUTH_INSECURE");
            }
        }

        var sampling = profile.Sampling ?? PrimarySampling.None;
        if (sampling.Temperature is < 0 or > 2 || double.IsNaN(sampling.Temperature ?? 0) || sampling.TopP is <= 0 or > 1 || double.IsNaN(sampling.TopP ?? 1))
        {
            throw new PrimaryProfileException("SAMPLING_INVALID");
        }

        var deadlines = profile.Deadlines ?? PrimaryDeadlines.Default;
        TimeSpan[] spans = [deadlines.Connect, deadlines.FirstByte, deadlines.Idle];
        if (spans.Any(s => s <= TimeSpan.Zero || s > deadlines.Total) || deadlines.Total > TimeSpan.FromHours(24))
        {
            throw new PrimaryProfileException("DEADLINE_INVALID");
        }

        var roots = profile.TrustRootsPem.IsDefault ? [] : profile.TrustRootsPem;
        foreach (var pem in roots)
        {
            try
            {
                using var certificate = X509Certificate2.CreateFromPem(pem);
            }
            catch (System.Security.Cryptography.CryptographicException e)
            {
                throw new PrimaryProfileException("TRUST_ROOT_INVALID", e);
            }
        }

        var disabled = profile.DisabledCapabilities.IsDefault ? [] : profile.DisabledCapabilities;
        if (disabled.Any(c => !Enum.IsDefined(c)))
        {
            throw new PrimaryProfileException("CAPABILITY_INVALID");
        }

        return profile with
        {
            BaseUri = baseUri,
            Sampling = sampling,
            Deadlines = deadlines,
            TrustRootsPem = roots,
            DisabledCapabilities = [.. disabled.Distinct().Order()],
        };
    }

    public static EndpointLocality LocalityOf(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) || !IPAddress.TryParse(uri.IdnHost, out var address))
        {
            return EndpointLocality.Remote;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return EndpointLocality.Loopback;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ? EndpointLocality.Lan : EndpointLocality.Remote;
        }

        var b = address.GetAddressBytes();
        var lan = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        return lan ? EndpointLocality.Lan : EndpointLocality.Remote;
    }

    private static Uri BaseUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || string.IsNullOrEmpty(uri.Host))
        {
            throw new PrimaryProfileException("ENDPOINT_INVALID");
        }

        // Rebuilt from its canonical form, so the serialized profile (and its fingerprint) never depends on spelling:
        // System.Text.Json writes Uri.OriginalString.
        var path = uri.GetLeftPart(UriPartial.Path);
        return new Uri(path.EndsWith('/') ? path : path + "/");
    }

    /// <summary>
    /// A relative path of plain segments that resolves under the base URI: same scheme, host, port and base path.
    /// A colon would let the path parse as a scheme ("v1:chat") or an absolute path ("https:/x").
    /// </summary>
    private static void Path(Uri baseUri, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 200 || path.StartsWith('/')
            || path.Split('/').Any(s => s is "" or "." or "..") || !path.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '~'))
        {
            throw new PrimaryProfileException("PATH_INVALID");
        }

        var resolved = new Uri(baseUri, path);
        if (resolved.Scheme != baseUri.Scheme || resolved.Authority != baseUri.Authority || !resolved.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.Ordinal))
        {
            throw new PrimaryProfileException("PATH_INVALID");
        }
    }

    private static bool Token(string? value, int max) =>
        !string.IsNullOrEmpty(value) && value.Length <= max && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
}
