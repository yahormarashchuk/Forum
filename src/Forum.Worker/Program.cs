using System.Text;
using System.Text.Json;
using Forum.Worker.Hosting;
using Forum.Worker.Staging;
using Forum.Worker.Verifier;

namespace Forum.Worker;

/// <summary>
/// <c>Forum.Worker serve --attempt-root &lt;absolute path&gt;</c>. The trusted host launcher supplies the controlled
/// root on the command line; everything else arrives as one request on stdin (see <see cref="WorkerProtocol"/>).
/// </summary>
internal static class Program
{
    private const int Usage = 2;
    private const int Rejected = 3;
    private const int Fault = 4;

    private static int Main(string[] args)
    {
        if (args is not ["serve", "--attempt-root", var root] || !Path.IsPathFullyQualified(root))
        {
            Console.Error.WriteLine("usage: Forum.Worker serve --attempt-root <absolute path>");
            return Usage;
        }

        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
        string? line;
        try
        {
            line = ReadBoundedLine(input, WorkerProtocol.MaxRequestBytes);
        }
        catch (Exception e) when (e is IOException or DecoderFallbackException)
        {
            Write(output, JsonSerializer.Serialize(new ErrorEventDto(1, null, "REQUEST_UNREADABLE"), WorkerJsonContext.Default.ErrorEventDto));
            return Rejected;
        }

        return Serve(root, input, output, line);
    }

    private static int Serve(string root, StreamReader input, StreamWriter output, string? line)
    {
        var sequence = 0L;
        string? error = "REQUEST_MISSING";
        var request = line is null ? null : WorkerProtocol.Parse(line, out error);
        if (request is null)
        {
            Write(output, JsonSerializer.Serialize(new ErrorEventDto(++sequence, null, error ?? "REQUEST_MALFORMED"), WorkerJsonContext.Default.ErrorEventDto));
            return Rejected;
        }

        Write(output, JsonSerializer.Serialize(
            new AcceptedEventDto(++sequence, request.AttemptId, WorkerProtocol.NonceDigest(request.Nonce), WorkerProtocol.Version),
            WorkerJsonContext.Default.AcceptedEventDto));

        using var cancellation = new CancellationTokenSource();
        var watcher = new Thread(() => WatchControl(input, cancellation)) { IsBackground = true, Name = "forum-control" };
        watcher.Start();

        VerifierResult result;
        var started = sequence;
        try
        {
            var verifier = WorkerProtocol.ToVerifier(request);
            result = OfflineBuildRecipe.Run(VerifierHost.Default(root), verifier, cancellation.Token, running =>
            {
                var next = Interlocked.Increment(ref started);
                Write(output, JsonSerializer.Serialize(new StartedEventDto(next, request.AttemptId, running.ProcessId), WorkerJsonContext.Default.StartedEventDto));
            });
        }
        catch (StagingException e)
        {
            Write(output, JsonSerializer.Serialize(new ErrorEventDto(Interlocked.Increment(ref started), request.AttemptId, e.Code), WorkerJsonContext.Default.ErrorEventDto));
            return Rejected;
        }
#pragma warning disable CA1031 // The Worker's last line: any fault must become an event, not a silent exit.
        catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // A Worker fault is reported, never silent; the Job already owns and terminates any launched tree. Native-layer
            // InvalidOperationException messages are fixed "<call> failed: <code>" strings and carry no paths.
            Write(output, JsonSerializer.Serialize(new ErrorEventDto(Interlocked.Increment(ref started), request.AttemptId, "WORKER_FAULT:" + e.GetType().Name, e is InvalidOperationException ? e.Message : null), WorkerJsonContext.Default.ErrorEventDto));
            return Fault;
        }

        sequence = Interlocked.Read(ref started);
        Write(output, JsonSerializer.Serialize(WorkerProtocol.Result(++sequence, request.AttemptId, result), WorkerJsonContext.Default.ResultEventDto));
        return 0;
    }

    /// <summary>A <c>cancel</c> line, or the host closing stdin, cancels the attempt.</summary>
    private static void WatchControl(StreamReader input, CancellationTokenSource cancellation)
    {
        try
        {
            while (ReadBoundedLine(input, 64) is { } command)
            {
                if (command == "cancel")
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string? ReadBoundedLine(StreamReader reader, int maxChars)
    {
        var builder = new StringBuilder();
        while (true)
        {
            var next = reader.Read();
            if (next < 0)
            {
                return builder.Length == 0 ? null : builder.ToString();
            }

            if (next == '\n')
            {
                return builder.ToString().TrimEnd('\r');
            }

            if (builder.Length >= maxChars)
            {
                throw new IOException("Control line exceeds its bound.");
            }

            builder.Append((char)next);
        }
    }

    private static readonly Lock OutputGate = new();

    private static void Write(StreamWriter output, string json)
    {
        lock (OutputGate)
        {
            output.WriteLine(json);
        }
    }
}
