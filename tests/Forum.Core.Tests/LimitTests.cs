using System.Text;
using Forum.Protocol;

namespace Forum.Core.Tests;

public sealed class LimitTests
{
    [Fact]
    public void PacketOverTheFrameLimitIsRejectedBeforeParsing()
    {
        var bytes = new byte[ProtocolLimits.MaxPacketBytes + 1];
        bytes.AsSpan().Fill((byte)' ');

        var result = PacketCodec.Decode(bytes);

        Assert.Equal(DiagnosticCodes.PacketTooLarge, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void LargestLegalManifestIsAccepted()
    {
        var baseline = PacketCodec.Decode(Vectors.Valid("minimal")).Packet!;
        var files = Enumerable.Range(0, 256)
            .Select(i => new InputFile { Path = $"src/File{i:D3}.cs", Size = 1024, Digest = "sha256:" + new string('a', 64) })
            .ToList();
        var packet = baseline with { InputFiles = files, PermittedChanges = [new PermittedChange { Path = "src/File000.cs", Operation = ChangeOperation.Modify }] };

        var bytes = PacketCodec.Encode(packet);
        var result = PacketCodec.Decode(bytes);

        Assert.True(result.Succeeded);
        Assert.True(bytes.Length < ProtocolLimits.MaxPacketBytes);
    }

    [Fact]
    public void LengthIsCountedInUnicodeScalarsNotBytes()
    {
        var baseline = PacketCodec.Decode(Vectors.Valid("minimal")).Packet!;
        var atLimit = baseline with { Objective = string.Concat(Enumerable.Repeat("🙂", 500)) };
        var overLimit = baseline with { Objective = string.Concat(Enumerable.Repeat("🙂", 501)) };

        Assert.True(PacketCodec.Decode(PacketCodec.Encode(atLimit)).Succeeded);
        var bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(PacketCodec.Encode(atLimit)).Replace(atLimit.Objective, overLimit.Objective, StringComparison.Ordinal));
        Assert.Contains(PacketCodec.Decode(bytes).Diagnostics, d => d.Code == DiagnosticCodes.TooLong);
    }

    [Fact]
    public void DiagnosticsAreBounded()
    {
        var baseline = PacketCodec.Decode(Vectors.Valid("minimal")).Packet!;
        var bad = Enumerable.Range(0, 200).Select(i => new PermittedChange { Path = $"../escape{i}", Operation = ChangeOperation.Create }).ToList();

        var diagnostics = PacketValidator.Validate(baseline with { PermittedChanges = bad });

        Assert.Equal(ProtocolLimits.MaxDiagnostics, diagnostics.Count);
        Assert.Equal(DiagnosticCodes.TooManyDiagnostics, diagnostics[^1].Code);
    }

    [Fact]
    public void InputDerivedTokensInDiagnosticsAreQuotedAndShortened()
    {
        var name = "field‮" + new string('x', 500);
        var json = Encoding.UTF8.GetString(Vectors.Valid("minimal")).Replace("{\"schemaVersion\"", "{\"" + name + "\":1,\"schemaVersion\"", StringComparison.Ordinal);

        var diagnostic = Assert.Single(PacketCodec.Decode(Encoding.UTF8.GetBytes(json)).Diagnostics);

        Assert.Equal(DiagnosticCodes.UnknownField, diagnostic.Code);
        Assert.DoesNotContain('‮', diagnostic.Message);
        Assert.True(diagnostic.Message.Length < 200);
    }

    [Theory]
    [InlineData("a.cs", true)]
    [InlineData("src/Deep/Path/File.Name.cs", true)]
    [InlineData("", false)]
    [InlineData("/rooted.cs", false)]
    [InlineData("src//double.cs", false)]
    [InlineData("src/./dot.cs", false)]
    [InlineData("src/../up.cs", false)]
    [InlineData("src/trailing.", false)]
    [InlineData("src/trailing ", false)]
    [InlineData("src/", false)]
    [InlineData("file.cs:stream", false)]
    [InlineData("//server/share/x.cs", false)]
    [InlineData("COM1.txt", false)]
    [InlineData("src/aux", false)]
    [InlineData("src/wild*.cs", false)]
    public void RelativePathRules(string path, bool safe)
    {
        Assert.Equal(safe, PacketValidator.IsSafeRelativePath(path));
    }
}

public sealed class DecoderRobustnessTests
{
    [Fact]
    public void DecodingArbitraryMutationsNeverThrows()
    {
        var random = new Random(20261214);
        var seeds = new[] { Vectors.Valid("session-renewal"), Vectors.Valid("unicode-prose") };
        byte[] interesting = [(byte)'"', (byte)'\\', (byte)'{', (byte)'}', (byte)'[', (byte)']', (byte)':', (byte)',', 0x00, 0x80, 0xC3, 0xED, 0xFF, (byte)'u'];
        for (var i = 0; i < 5000; i++)
        {
            var bytes = (byte[])seeds[i % seeds.Length].Clone();
            for (var edits = random.Next(1, 4); edits > 0; edits--)
            {
                var at = random.Next(bytes.Length);
                bytes[at] = random.Next(2) == 0 ? interesting[random.Next(interesting.Length)] : (byte)random.Next(256);
            }

            var result = PacketCodec.Decode(bytes);
            Assert.True(result.Succeeded || result.Diagnostics.Count > 0, $"case {i}: rejected without a diagnostic");
        }
    }

    [Theory]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"objective\":\"\\udc00\"}")]
    [InlineData("\"just a string\"")]
    [InlineData("null")]
    [InlineData("")]
    public void HostileFragmentsAreDiagnosedNotThrown(string json)
    {
        Assert.NotEmpty(PacketCodec.Decode(System.Text.Encoding.UTF8.GetBytes(json)).Diagnostics);
    }
}
