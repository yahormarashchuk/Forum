using System.Text.Json;

namespace Forum.Core.Tests;

/// <summary>Loads the committed protocol v1 golden vectors and the published schema.</summary>
internal static class Vectors
{
    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "protocol-v1");
    private static readonly JsonElement Expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Directory, "expected.json"))).RootElement;

    public static TheoryData<string> ValidNames => [.. Expected.GetProperty("valid").EnumerateObject().Select(p => p.Name)];

    public static TheoryData<string> InvalidNames => [.. Expected.GetProperty("invalid").EnumerateObject().Select(p => p.Name)];

    public static byte[] Valid(string name) => File.ReadAllBytes(Path.Combine(Directory, "valid", name + ".json"));

    public static byte[] Invalid(string name) => File.ReadAllBytes(Path.Combine(Directory, "invalid", name + ".json"));

    public static string ExpectedDigest(string name) => Expected.GetProperty("valid").GetProperty(name).GetString()!;

    public static string ExpectedCode(string name) => Expected.GetProperty("invalid").GetProperty(name).GetString()!;

    public static JsonElement Schema() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sealed-packet.v1.schema.json"))).RootElement;
}
