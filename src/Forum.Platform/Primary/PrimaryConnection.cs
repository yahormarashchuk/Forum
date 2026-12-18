using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Forum.Core.Primary;

namespace Forum.Platform.Primary;

/// <summary>
/// HTTP transport for one primary profile. Requests go only to the profile's base URI: redirects are refused, no
/// proxy or cookies are used, TLS uses normal validation plus any explicit organization roots, and the optional
/// secret header is attached per request to that origin only. Deadlines for connect, first byte, idle reads and
/// total time are separate and map to stable codes.
/// </summary>
internal sealed class PrimaryConnection : IDisposable
{
    private static readonly HttpRequestOptionsKey<CallTimer> TimerKey = new("forum.primary.timer");
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HttpClient _http;
    private readonly X509Certificate2Collection _roots = [];
    private readonly (string Name, string Value)? _auth;

    public PrimaryConnection(PrimaryProfile profile, string? secret, IPrimaryTelemetry? telemetry, HttpMessageHandler? handler = null)
    {
        // Validated again here, whatever the caller holds: no path reaches the network with an unchecked destination,
        // and a secret never travels over plain HTTP off loopback.
        profile = PrimaryProfileRules.Validate(profile);
        Profile = profile;
        Telemetry = telemetry;
        if (profile.Auth is { } auth)
        {
            if (string.IsNullOrEmpty(secret))
            {
                throw new PrimaryEndpointException(PrimaryErrorCodes.SecretMissing, requestSent: false);
            }

            if (secret.Any(c => char.IsControl(c)))
            {
                throw new PrimaryEndpointException("SECRET_INVALID", requestSent: false);
            }

            _auth = (auth.HeaderName, auth.Scheme is null ? secret : auth.Scheme + " " + secret);
        }

        if (handler is SocketsHttpHandler { AllowAutoRedirect: true } or HttpClientHandler { AllowAutoRedirect: true })
        {
            throw new ArgumentException("The handler must not follow redirects.", nameof(handler));
        }

        _http = new HttpClient(handler ?? CreateHandler(profile), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public PrimaryProfile Profile { get; }

    public IPrimaryTelemetry? Telemetry { get; }

    public string Destination => Profile.ChatUri.AbsoluteUri;

    public async Task<PrimaryExchange> SendAsync(HttpMethod method, string path, byte[]? body, string accept, PrimaryCallKind kind, CancellationToken cancellationToken)
    {
        var timer = new CallTimer();
        var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(Profile.Deadlines.Total);
        var uri = new Uri(Profile.BaseUri, path);
        if (uri.Scheme != Profile.BaseUri.Scheme || uri.Authority != Profile.BaseUri.Authority || !uri.AbsolutePath.StartsWith(Profile.BaseUri.AbsolutePath, StringComparison.Ordinal))
        {
            total.Dispose();
            throw new PrimaryEndpointException(PrimaryErrorCodes.EndpointInvalid, requestSent: false);
        }

        using var request = new HttpRequestMessage(method, uri);
        request.Options.Set(TimerKey, timer);
        request.Headers.Accept.ParseAdd(accept);
        if (_auth is { } auth)
        {
            request.Headers.TryAddWithoutValidation(auth.Name, auth.Value);
        }

        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        HttpResponseMessage response;
        try
        {
            using var firstByte = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            firstByte.CancelAfter(Profile.Deadlines.FirstByte);
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, firstByte.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw total.IsCancellationRequested
                    ? Fail(PrimaryErrorCodes.TotalTimeout, timer.RequestMayBeSent, kind, timer)
                    : timer.EstablishPending || (!timer.ConnectStarted && !firstByte.IsCancellationRequested)
                        ? Fail(PrimaryErrorCodes.ConnectTimeout, false, kind, timer)
                        : Fail(PrimaryErrorCodes.FirstByteTimeout, true, kind, timer);
            }
            catch (HttpRequestException e) when (e is not PrimaryEndpointException)
            {
                throw e.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => Fail(PrimaryErrorCodes.ConnectFailed, false, kind, timer, e),
                    HttpRequestError.ConnectionError when timer.EstablishPending => Fail(PrimaryErrorCodes.ConnectFailed, false, kind, timer, e),
                    HttpRequestError.SecureConnectionError => Fail(PrimaryErrorCodes.TlsRejected, false, kind, timer, e),
                    HttpRequestError.InvalidResponse => Fail(PrimaryErrorCodes.MalformedResponse, true, kind, timer, e),
                    _ => Fail(PrimaryErrorCodes.ConnectionLost, timer.RequestMayBeSent, kind, timer, e),
                };
            }

            timer.HeadersReceived();
            var status = response.StatusCode;
            if ((int)status is >= 300 and < 400)
            {
                response.Dispose();
                throw Fail(PrimaryErrorCodes.RedirectRefused, true, kind, timer, status: status);
            }

            if (status == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = response.Headers.RetryAfter is { } header ? header.Delta ?? (header.Date - DateTimeOffset.UtcNow) : null;
                response.Dispose();
                throw Fail(PrimaryErrorCodes.RateLimited, true, kind, timer, status: status, retryAfter: retryAfter is { } r && r > TimeSpan.Zero ? r : null);
            }

            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw Fail(PrimaryErrorCodes.HttpStatus, true, kind, timer, status: status);
            }

            Stream stream;
            try
            {
                stream = await response.Content.ReadAsStreamAsync(total.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                response.Dispose();
                throw Fail(PrimaryErrorCodes.TotalTimeout, true, kind, timer);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            var exchange = new PrimaryExchange(this, response, stream, total, timer, kind, cancellationToken);
            total = null!;
            return exchange;
        }
        finally
        {
            total?.Dispose();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var root in _roots)
        {
            root.Dispose();
        }
    }

    internal PrimaryEndpointException Fail(string code, bool sent, PrimaryCallKind kind, CallTimer timer, Exception? inner = null, HttpStatusCode? status = null, TimeSpan? retryAfter = null)
    {
        Record(kind, timer, code, status is null ? null : (int)status, 0, 0);
        return new PrimaryEndpointException(code, sent, status, retryAfter, inner);
    }

    /// <summary>Telemetry never changes the outcome of a call: a failing sink is ignored.</summary>
    internal void Record(PrimaryCallKind kind, CallTimer timer, string outcome, int? status, int outputChars, int droppedReasoning)
    {
        if (Telemetry is null)
        {
            return;
        }

        var record = new PrimaryCallRecord(
            Destination,
            Profile.Transport,
            Profile.Model,
            kind,
            timer.ConnectMs,
            timer.FirstByteMs,
            timer.FirstTokenMs,
            timer.DrainMs,
            timer.Elapsed.TotalMilliseconds,
            outcome,
            status,
            outputChars,
            droppedReasoning);
        try
        {
            Telemetry.Record(record);
        }
#pragma warning disable CA1031 // A telemetry sink must not mask the coded result or skip disposal.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            throw new PrimaryEndpointException(PrimaryErrorCodes.MalformedResponse, true, inner: e);
        }
    }

    private SocketsHttpHandler CreateHandler(PrimaryProfile profile)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = profile.Deadlines.Connect,
            MaxResponseHeadersLength = 64,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectCallback = async (context, token) =>
            {
                context.InitialRequestMessage.Options.TryGetValue(TimerKey, out var timer);
                timer?.ConnectStarting();
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }

                timer?.ConnectFinished();
                return new NetworkStream(socket, ownsSocket: true);
            },

            // Runs after TLS (or at once for HTTP): only from here on can a request have been written.
            PlaintextStreamFilter = (context, _) =>
            {
                context.InitialRequestMessage.Options.TryGetValue(TimerKey, out var timer);
                timer?.Established();
                return ValueTask.FromResult(context.PlaintextStream);
            },
        };

        if (!profile.TrustRootsPem.IsEmpty)
        {
            foreach (var pem in profile.TrustRootsPem)
            {
                _roots.Add(X509Certificate2.CreateFromPem(pem));
            }

            handler.SslOptions.RemoteCertificateValidationCallback = ValidateWithRoots;
        }

        return handler;
    }

    /// <summary>Normal validation, or a chain to an explicit organization root. Name and presence errors always fail.</summary>
    private bool ValidateWithRoots(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.AddRange(_roots);

        // Organization roots are often offline CAs without reachable revocation endpoints.
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // Server authentication.
        if (chain is not null)
        {
            foreach (var element in chain.ChainElements.Skip(1))
            {
                custom.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        return custom.Build(leaf);
    }
}

/// <summary>Per-call timestamps: connect, headers, first token and drain.</summary>
internal sealed class CallTimer
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _connectStart;
    private long _connectEnd;
    private int _established;
    private long _headers;
    private long _firstToken;
    private long _end;

    public bool ConnectStarted => Volatile.Read(ref _connectStart) != 0;

    public bool Connected => Volatile.Read(ref _connectEnd) != 0;

    /// <summary>The connection is usable for HTTP: TCP connected and, for HTTPS, the TLS handshake finished.</summary>
    public bool IsEstablished => Volatile.Read(ref _established) != 0;

    /// <summary>This call opened a connection that is not yet usable (TCP connect or TLS handshake in progress).</summary>
    public bool EstablishPending => ConnectStarted && !IsEstablished;

    /// <summary>False only when the request certainly never left: this call's own connection never became usable.</summary>
    public bool RequestMayBeSent => IsEstablished || !ConnectStarted;

    public double? ConnectMs => Connected ? Stopwatch.GetElapsedTime(_connectStart, _connectEnd).TotalMilliseconds : null;

    public double? FirstByteMs => _headers == 0 ? null : Stopwatch.GetElapsedTime(_start, _headers).TotalMilliseconds;

    public double? FirstTokenMs => _firstToken == 0 ? null : Stopwatch.GetElapsedTime(_start, _firstToken).TotalMilliseconds;

    public double? DrainMs => _firstToken == 0 || _end == 0 ? null : Stopwatch.GetElapsedTime(_firstToken, _end).TotalMilliseconds;

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start, _end == 0 ? Stopwatch.GetTimestamp() : _end);

    public void ConnectStarting() => Volatile.Write(ref _connectStart, Stopwatch.GetTimestamp());

    public void ConnectFinished() => Volatile.Write(ref _connectEnd, Stopwatch.GetTimestamp());

    public void Established() => Volatile.Write(ref _established, 1);

    public void HeadersReceived() => _headers = Stopwatch.GetTimestamp();

    public void Token()
    {
        if (_firstToken == 0)
        {
            _firstToken = Stopwatch.GetTimestamp();
        }
    }

    public void Ended() => _end = Stopwatch.GetTimestamp();
}

/// <summary>
/// One open response: bounded line reads with idle and total deadlines, strict UTF-8 per complete line (so a
/// multi-byte character split across reads is never corrupted), and telemetry on completion.
/// </summary>
internal sealed class PrimaryExchange : IAsyncDisposable
{
    public const int MaxLineBytes = 4 << 20;
    public const long MaxBodyBytes = 64L << 20;

    private readonly PrimaryConnection _connection;
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private readonly CancellationTokenSource _total;
    private readonly CancellationToken _user;
    private readonly PrimaryCallKind _kind;
    private byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;
    private long _read;
    private bool _eof;
    private bool _recorded;
    private string? _expired;

    public PrimaryExchange(PrimaryConnection connection, HttpResponseMessage response, Stream body, CancellationTokenSource total, CallTimer timer, PrimaryCallKind kind, CancellationToken user)
    {
        _connection = connection;
        _response = response;
        _body = body;
        _total = total;
        _user = user;
        Timer = timer;
        _kind = kind;
    }

    public CallTimer Timer { get; }

    public string? MediaType => _response.Content.Headers.ContentType?.MediaType;

    public int Status => (int)_response.StatusCode;

    /// <summary>The next line without its terminator, or null at the end of the body.</summary>
    public async ValueTask<string?> ReadLineAsync()
    {
        while (true)
        {
            var span = _buffer.AsSpan(_start, _end - _start);
            var newline = span.IndexOf((byte)'\n');
            if (newline >= 0)
            {
                var line = span[..newline];
                _start += newline + 1;
                return PrimaryConnection.Decode(line.EndsWith("\r"u8) ? line[..^1] : line);
            }

            if (_eof)
            {
                if (_end == _start)
                {
                    return null;
                }

                var rest = PrimaryConnection.Decode(span);
                _start = _end;
                return rest;
            }

            if (_end - _start >= MaxLineBytes)
            {
                throw Fail(PrimaryErrorCodes.ResponseTooLarge);
            }

            if (_start > 0)
            {
                span.CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Min(_buffer.Length * 2, MaxLineBytes + 1));
            }

            await FillAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The whole remaining body (bounded).</summary>
    public async Task<byte[]> ReadAllAsync(int maxBytes)
    {
        using var all = new MemoryStream();
        all.Write(_buffer, _start, _end - _start);
        _start = _end = 0;
        while (!_eof)
        {
            await FillAsync().ConfigureAwait(false);
            all.Write(_buffer, 0, _end);
            if (all.Length > maxBytes)
            {
                throw Fail(PrimaryErrorCodes.ResponseTooLarge);
            }

            _end = 0;
        }

        return all.ToArray();
    }

    public PrimaryEndpointException Fail(string code, Exception? inner = null)
    {
        Timer.Ended();
        _recorded = true;
        return _connection.Fail(code, true, _kind, Timer, inner);
    }

    public void Complete(string outcome, int outputChars, int droppedReasoning)
    {
        if (_recorded)
        {
            return;
        }

        _recorded = true;
        Timer.Ended();
        _connection.Record(_kind, Timer, outcome, Status, outputChars, droppedReasoning);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_recorded)
        {
            Complete(_user.IsCancellationRequested ? "CANCELLED" : "ABANDONED", 0, 0);
        }

        await _body.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
        _total.Dispose();
    }

    private async Task FillAsync()
    {
        _user.ThrowIfCancellationRequested();
        if (_expired is { } expired)
        {
            throw Fail(expired);
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(_total.Token);
        idle.CancelAfter(_connection.Profile.Deadlines.Idle);
        int read;
        try
        {
            read = await _body.ReadAsync(_buffer.AsMemory(_end), idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!_user.IsCancellationRequested)
        {
            throw Fail(Deadline(), e);
        }
        catch (ObjectDisposedException e) when (_user.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, e, _user);
        }
        catch (ObjectDisposedException e)
        {
            // Defensive: a teardown this exchange did not see coming is still a coded failure, never a raw exception.
            throw Fail(idle.IsCancellationRequested ? Deadline() : PrimaryErrorCodes.ConnectionLost, e);
        }
        catch (IOException e) when (!_user.IsCancellationRequested)
        {
            throw Fail(PrimaryErrorCodes.ConnectionLost, e);
        }
        catch (HttpRequestException e) when (!_user.IsCancellationRequested && e is not PrimaryEndpointException)
        {
            throw Fail(PrimaryErrorCodes.ConnectionLost, e);
        }

        // The handler tears the connection down from the deadline's cancellation callback. When that callback races a
        // read that still completes with data, the read returns normally but the connection is gone, and the next read
        // would throw ObjectDisposedException synchronously, outside the handler's cancellation mapping. The bytes in
        // hand are valid and are delivered; the next read fails with the deadline that fired.
        if (idle.IsCancellationRequested && !_user.IsCancellationRequested)
        {
            _expired = Deadline();
        }

        if (read == 0)
        {
            _eof = true;
            return;
        }

        _end += read;
        _read += read;
        if (_read > MaxBodyBytes)
        {
            throw Fail(PrimaryErrorCodes.ResponseTooLarge);
        }
    }

    private string Deadline() => _total.IsCancellationRequested ? PrimaryErrorCodes.TotalTimeout : PrimaryErrorCodes.IdleTimeout;
}
