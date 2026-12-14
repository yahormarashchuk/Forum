using Forum.Protocol;

namespace Forum.Core.Tests;

public sealed class GoldenVectorTests
{
    public static TheoryData<string> Valid => Vectors.ValidNames;

    public static TheoryData<string> Invalid => Vectors.InvalidNames;

    [Theory]
    [MemberData(nameof(Valid))]
    public void ValidVectorDecodesWithTheIndependentlyComputedDigest(string name)
    {
        var bytes = Vectors.Valid(name);
        var result = PacketCodec.Decode(bytes);

        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Code + " " + d.Field)));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(Vectors.ExpectedDigest(name), result.Digest);
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void ValidVectorRoundTripsExactly(string name)
    {
        var bytes = Vectors.Valid(name);
        var packet = PacketCodec.Decode(bytes).Packet!;

        var encoded = PacketCodec.Encode(packet);

        Assert.Equal(bytes, encoded);
        Assert.Equal(encoded, PacketCodec.Encode(PacketCodec.Decode(encoded).Packet!));
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void InvalidVectorIsRejectedWithItsCode(string name)
    {
        var result = PacketCodec.Decode(Vectors.Invalid(name));

        Assert.False(result.Succeeded);
        Assert.Null(result.Digest);
        Assert.Contains(result.Diagnostics, d => d.Code == Vectors.ExpectedCode(name) && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void EncodeRefusesAnInvalidPacket()
    {
        var packet = PacketCodec.Decode(Vectors.Valid("minimal")).Packet! with { TaskId = "not valid!" };

        Assert.Throws<InvalidOperationException>(() => PacketCodec.Encode(packet));
    }
}
