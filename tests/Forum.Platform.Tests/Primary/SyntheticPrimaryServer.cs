using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Forum.Platform.Tests.Primary;

/// <summary>One request as the synthetic server received it.</summary>
internal sealed record SyntheticRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonObject Json => JsonNode.Parse(Body)!.AsObject();
}

/// <summary>
/// A scripted HTTP/1.1 response: status, headers and body parts written with optional delays, then close (or hold
/// the connection open, or reset it). The body is close-delimited, as streaming servers commonly send it.
/// </summary>
internal sealed class SyntheticResponse
{
    public int Status { get; init; } = 200;

    public List<(string Name, string Value)> Headers { get; } = [];

    public List<(byte[] Bytes, TimeSpan Delay)> Parts { get; } = [];

    /// <summary>After the parts, keep the connection open until the client closes it.</summary>
    public bool HoldOpen { get; init; }

    /// <summary>Wait this long before sending the status line.</summary>
    public TimeSpan HeaderDelay { get; init; }

    public static SyntheticResponse Json(string json, int status = 200) => Body("application/json", Encoding.UTF8.GetBytes(json), status);

    public static SyntheticResponse Body(string contentType, byte[] body, int status = 200)
    {
        var response = new SyntheticResponse { Status = status };
        response.Headers.Add(("Content-Type", contentType));
        response.Parts.Add((body, TimeSpan.Zero));
        return response;
    }

    /// <summary>SSE: each payload as one <c>data:</c> event, optionally followed by <c>[DONE]</c>.</summary>
    public static SyntheticResponse Sse(IEnumerable<string> payloads, bool done = true, bool holdOpen = false)
    {
        var text = new StringBuilder();
        foreach (var payload in payloads)
        {
            text.Append("data: ").Append(payload).Append("\n\n");
        }

        if (done)
        {
            text.Append("data: [DONE]\n\n");
        }

        var response = new SyntheticResponse { HoldOpen = holdOpen };
        response.Headers.Add(("Content-Type", "text/event-stream"));
        response.Parts.Add((Encoding.UTF8.GetBytes(text.ToString()), TimeSpan.Zero));
        return response;
    }

    /// <summary>NDJSON: one JSON object per line.</summary>
    public static SyntheticResponse Ndjson(IEnumerable<string> lines, bool holdOpen = false)
    {
        var response = new SyntheticResponse { HoldOpen = holdOpen };
        response.Headers.Add(("Content-Type", "application/x-ndjson"));
        response.Parts.Add((Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n"))), TimeSpan.Zero));
        return response;
    }

    /// <summary>Re-cuts the body into parts of <paramref name="size"/> bytes, each written separately.</summary>
    public SyntheticResponse Fragment(int size, TimeSpan delay = default)
    {
        var all = Parts.SelectMany(p => p.Bytes).ToArray();
        Parts.Clear();
        for (var i = 0; i < all.Length; i += size)
        {
            Parts.Add((all[i..Math.Min(all.Length, i + size)], delay));
        }

        return this;
    }

    /// <summary>Delays every part after the first by <paramref name="delay"/>.</summary>
    public SyntheticResponse Paced(TimeSpan delay)
    {
        for (var i = 1; i < Parts.Count; i++)
        {
            Parts[i] = (Parts[i].Bytes, delay);
        }

        return this;
    }
}

/// <summary>
/// Raw-socket HTTP/1.1 server on 127.0.0.1 (optionally TLS) for adapter tests: real fragmentation, delays, TLS
/// failures, redirects and connection drops. It records every request and when the client closed each connection.
/// </summary>
internal sealed class SyntheticPrimaryServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<SyntheticRequest, SyntheticResponse> _handler;
    private readonly X509Certificate2? _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _connections = [];
    private readonly Task _accept;

    public SyntheticPrimaryServer(Func<SyntheticRequest, SyntheticResponse> handler, X509Certificate2? certificate = null)
    {
        _handler = handler;
        _certificate = certificate;
        _listener.Start();
        _accept = AcceptAsync();
    }

    public Uri BaseUri => new((_certificate is null ? "http" : "https") + "://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/");

    public ConcurrentQueue<SyntheticRequest> Requests { get; } = new();

    /// <summary>Stopwatch timestamps at which a client closed a held-open connection.</summary>
    public ConcurrentQueue<long> ClientClosedAt { get; } = new();

    public SemaphoreSlim ClientClosed { get; } = new(0);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _accept;
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException or OperationCanceledException)
        {
        }

        Task[] pending;
        lock (_connections)
        {
            pending = [.. _connections];
        }

        await Task.WhenAll(pending.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        _stop.Dispose();
        ClientClosed.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            lock (_connections)
            {
                _connections.Add(ServeAsync(client));
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            Stream stream = client.GetStream();
            try
            {
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream);
                    stream = tls;
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                }

                var request = await ReadRequestAsync(stream);
                if (request is null)
                {
                    return;
                }

                Requests.Enqueue(request);
                var response = _handler(request);
                await Task.Delay(response.HeaderDelay, _stop.Token);
                var head = new StringBuilder().Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n");
                foreach (var (name, value) in response.Headers)
                {
                    head.Append(name).Append(": ").Append(value).Append("\r\n");
                }

                head.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                await stream.FlushAsync(_stop.Token);

                // For a held-open response, watch for the client's close while still writing: the client sends
                // nothing more, so a read returns exactly when it closes (or resets) the connection.
                var closed = response.HoldOpen ? WatchCloseAsync(stream) : null;
                try
                {
                    foreach (var (bytes, delay) in response.Parts)
                    {
                        if (delay > TimeSpan.Zero)
                        {
                            await Task.WhenAny(Task.Delay(delay, _stop.Token), closed ?? Task.Delay(Timeout.Infinite, _stop.Token));
                        }

                        if (closed is { IsCompleted: true })
                        {
                            break;
                        }

                        await stream.WriteAsync(bytes, _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                    }
                }
                catch (Exception e) when (closed is not null && e is IOException or SocketException)
                {
                    // Writing to a connection the client already closed.
                }

                if (closed is not null)
                {
                    await closed;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or System.ComponentModel.Win32Exception or SocketException or ObjectDisposedException)
            {
                // The client went away or refused the certificate; both are outcomes under test.
            }
            finally
            {
                await stream.DisposeAsync();
            }
        }
    }

    private async Task WatchCloseAsync(Stream stream)
    {
        var probe = new byte[1];
        try
        {
            while (await stream.ReadAsync(probe, _stop.Token) > 0)
            {
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }

        ClientClosedAt.Enqueue(Stopwatch.GetTimestamp());
        ClientClosed.Release();
    }

    private static async Task<SyntheticRequest?> ReadRequestAsync(Stream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (!(buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return null;
            }

            buffer.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString([.. buffer]).Split("\r\n");
        var start = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            headers[line[..colon]] = line[(colon + 1)..].Trim();
        }

        var length = headers.TryGetValue("Content-Length", out var value) ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return new SyntheticRequest(start[0], start[1], headers, Encoding.UTF8.GetString(body));
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        302 => "Found",
        307 => "Temporary Redirect",
        400 => "Bad Request",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    };
}

/// <summary>Synthetic certificates: a private CA and leaves for 127.0.0.1 or another name.</summary>
internal static class TestCertificates
{
    public static (X509Certificate2 Ca, string CaPem) Authority(string name = "Forum Test Root")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (ca, ca.ExportCertificatePem());
    }

    /// <summary>A server certificate issued by <paramref name="ca"/> for <paramref name="ip"/> or <paramref name="dns"/>.</summary>
    public static X509Certificate2 Leaf(X509Certificate2 ca, IPAddress? ip = null, string? dns = null, string usage = "1.3.6.1.5.5.7.3.1")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=forum-synthetic", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        if (ip is not null)
        {
            names.AddIpAddress(ip);
        }

        if (dns is not null)
        {
            names.AddDnsName(dns);
        }

        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        var serial = RandomNumberGenerator.GetBytes(12);
        using var issued = request.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7), serial);
        using var withKey = issued.CopyWithPrivateKey(key);

        // SChannel needs a persisted-style key: round-trip through PKCS#12.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}
