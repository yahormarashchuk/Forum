using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Forum.Core.Primary;
using Forum.Platform.Primary;

namespace Forum.Platform.Tests.Primary;

/// <summary>
/// A deadline that fires just as a read completes: SocketsHttpHandler disposes the connection from the deadline's
/// cancellation callback, the read still returns its data, and the next read on the next (uncancelled) token throws
/// ObjectDisposedException synchronously, outside the handler's own cancellation mapping. Every such path must surface
/// the coded deadline, with the data already received still delivered.
/// </summary>
public sealed class TeardownRaceTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Deadlines => [PrimaryErrorCodes.IdleTimeout, PrimaryErrorCodes.TotalTimeout];

    [Theory]
    [MemberData(nameof(Deadlines))]
    public async Task ADeadlineThatTearsDownAReadThatStillReturnsDataFailsTheNextReadWithItsCode(string code)
    {
        // Idle may not exceed total, so for the total case an earlier read takes most of the budget: the racing read's
        // own idle deadline then lies far beyond the total deadline that fires during it.
        var idle = code == PrimaryErrorCodes.IdleTimeout;
        var deadlines = idle
            ? new PrimaryDeadlines(Long, Long, TimeSpan.FromMilliseconds(150), Long)
            : new PrimaryDeadlines(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        var body = new TornDownBody("data: first\n", idle ? TimeSpan.Zero : TimeSpan.FromSeconds(1));
        var telemetry = new RecordingTelemetry();
        using var connection = Connect(deadlines, body, telemetry);
        await using var exchange = await connection.SendAsync(HttpMethod.Post, "v1/chat/completions", [], "text/event-stream", PrimaryCallKind.Stream, Token);

        Assert.Equal("data: first", await exchange.ReadLineAsync());
        var failure = await Assert.ThrowsAsync<PrimaryEndpointException>(async () => await exchange.ReadLineAsync());

        Assert.Equal(code, failure.Code);
        Assert.True(failure.RequestSent);
        Assert.Null(failure.StatusCode);
        Assert.Equal(code, Assert.Single(telemetry.Records).Outcome);
        Assert.Equal(0, body.DisposedReads); // The torn-down connection is never read again.
    }

    [Fact]
    public async Task DataThatCompletesTheBodyIsNotFailedByTheDeadlineThatRacedIt()
    {
        var body = new TornDownBody("data: last\n");
        var telemetry = new RecordingTelemetry();
        using var connection = Connect(new PrimaryDeadlines(Long, Long, TimeSpan.FromMilliseconds(150), Long), body, telemetry);
        await using var exchange = await connection.SendAsync(HttpMethod.Post, "v1/chat/completions", [], "text/event-stream", PrimaryCallKind.Stream, Token);

        // The caller needs no further read: the stream's own end was in the bytes already received.
        Assert.Equal("data: last", await exchange.ReadLineAsync());
        exchange.Complete("COMPLETED", 4, 0);
        Assert.Equal("COMPLETED", Assert.Single(telemetry.Records).Outcome);
        Assert.Equal(0, body.DisposedReads);
    }

    [Fact]
    public async Task UserCancellationThatRacesAReadStaysACancellationAndNeverATimeout()
    {
        var body = new TornDownBody("data: first\n");
        using var user = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var connection = Connect(new PrimaryDeadlines(Long, Long, Long, Long), body, null);
        await using var exchange = await connection.SendAsync(HttpMethod.Post, "v1/chat/completions", [], "text/event-stream", PrimaryCallKind.Stream, user.Token);

        var first = exchange.ReadLineAsync().AsTask();
        await body.ReadPending.WaitAsync(Token);
        await user.CancelAsync();

        Assert.Equal("data: first", await first);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await exchange.ReadLineAsync());
        Assert.IsNotType<PrimaryEndpointException>(cancelled);
        Assert.Equal(user.Token, cancelled.CancellationToken);
    }

    private static PrimaryConnection Connect(PrimaryDeadlines deadlines, TornDownBody body, IPrimaryTelemetry? telemetry) =>
        new(Kit.Profile(PrimaryTransport.OpenAiCompatible, new Uri("http://127.0.0.1:9/"), deadlines), null, telemetry, new BodyHandler(body));

    private sealed class BodyHandler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    /// <summary>
    /// Behaves like SocketsHttpHandler's connection-close body under the race: the first read completes with data only
    /// once its token is cancelled, after the cancellation has torn the connection down; any later read checks its own
    /// token and then throws ObjectDisposedException synchronously. With a lead, an earlier read returns the first byte
    /// after that delay and the racing read returns the rest.
    /// </summary>
    private sealed class TornDownBody(string first, TimeSpan lead = default) : Stream
    {
        private readonly byte[] _first = Encoding.UTF8.GetBytes(first);
        private bool _led = lead <= TimeSpan.Zero;
        private readonly TaskCompletionSource _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _torn;
        private int _disposedReads;

        public Task ReadPending => _pending.Task;

        public int DisposedReads => Volatile.Read(ref _disposedReads);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_torn)
            {
                Interlocked.Increment(ref _disposedReads);
                throw new ObjectDisposedException("System.Net.Sockets.NetworkStream");
            }

            return FirstAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private async ValueTask<int> FirstAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_led)
            {
                _led = true;
                await Task.Delay(lead, CancellationToken.None).ConfigureAwait(false);
                buffer.Span[0] = _first[0];
                return 1;
            }

            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() =>
            {
                _torn = true;
                fired.TrySetResult();
            }))
            {
                _pending.TrySetResult();
                await fired.Task.ConfigureAwait(false);
            }

            var rest = lead > TimeSpan.Zero ? _first.AsMemory(1) : _first;
            rest.CopyTo(buffer);
            return rest.Length;
        }
    }
}
