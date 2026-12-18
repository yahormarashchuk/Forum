using System.Text.Json.Serialization;

namespace Forum.Desktop.Startup;

/// <summary>Source-generated JSON metadata for the startup report.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(StartupReport))]
internal sealed partial class StartupJsonContext : JsonSerializerContext;
