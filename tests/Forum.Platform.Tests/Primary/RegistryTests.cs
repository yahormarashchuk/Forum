using System.Runtime.Versioning;
using Forum.Core.Chats;
using Forum.Core.Primary;
using Forum.Platform.Primary;
using Forum.Platform.Storage;

namespace Forum.Platform.Tests.Primary;

/// <summary>The profile registry, capability cache and OS vault.</summary>
public sealed class RegistryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly PrimaryProfile Local = PrimaryProfile.Create("Local Ollama", PrimaryTransport.OllamaNative, new Uri("http://127.0.0.1:11434/"), "qwen3:14b", 16384, 2048);

    private static readonly PrimaryProfile Remote = PrimaryProfile.Create("Remote gateway", PrimaryTransport.OpenAiCompatible, new Uri("https://primary.example/"), "model-a", 128000, 4096)
        with
    { Auth = new PrimaryAuth("Authorization", "remote-gateway", "Bearer") };

    [Fact]
    public async Task ProfilesRoundTripWithOptimisticVersionsAndUniqueNames()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());

        var local = await store.SaveProfileAsync(Local, 0, Token);
        var remote = await store.SaveProfileAsync(Remote, 0, Token);
        Assert.Equal(1, local.Version);
        Assert.Equal(FrozenProfile.Freeze(Local).Fingerprint, local.Fingerprint);
        Assert.Equal(["Local Ollama", "Remote gateway"], (await store.ListProfilesAsync(Token)).Select(p => p.Profile.Name));
        Assert.Equal(Remote.Auth, (await store.GetProfileAsync(Remote.Id, Token))!.Profile.Auth);

        Assert.Equal("VERSION_CONFLICT", (await Assert.ThrowsAsync<PrimaryProfileException>(() => store.SaveProfileAsync(Local with { Model = "qwen3:8b" }, 0, Token))).Code);
        Assert.Equal("NAME_TAKEN", (await Assert.ThrowsAsync<PrimaryProfileException>(() => store.SaveProfileAsync(Remote with { Name = "Local Ollama" }, 1, Token))).Code);
        Assert.Equal("ENDPOINT_INSECURE", (await Assert.ThrowsAsync<PrimaryProfileException>(() => store.SaveProfileAsync(Remote with { BaseUri = new Uri("http://primary.example/") }, 1, Token))).Code);

        var updated = await store.SaveProfileAsync(Local with { Model = "qwen3:8b" }, 1, Token);
        Assert.Equal(2, updated.Version);
        Assert.NotEqual(local.Fingerprint, updated.Fingerprint);
        Assert.True(await store.DeleteProfileAsync(Local.Id, Token));
        Assert.Null(await store.GetProfileAsync(Local.Id, Token));
    }

    [Fact]
    public async Task CapabilityReportsAreCachedByKeyExpireAndAreDroppedWhenTheProfileChanges()
    {
        using var directory = new TestDirectory();

        await using var store = ChatDatabase.Open(directory.Options());
        await store.SaveProfileAsync(Local, 0, Token);
        var now = DateTimeOffset.UtcNow;
        var key = CapabilityReport.KeyFor(Local, "0.40", "ollama-native/1");
        var report = new CapabilityReport(key, Local.ChatUri.AbsoluteUri, Local.Model, "0.40", "ollama-native/1", now, now.AddHours(24), [new CapabilityObservation(PrimaryCapability.JsonSchema, CapabilityState.ObservedFailing, "HTTP_STATUS_400")]);
        await store.SaveCapabilitiesAsync(Local.Id, FrozenProfile.Freeze(Local).Fingerprint, report, Token);

        Assert.Equal(CapabilityState.ObservedFailing, (await store.GetCapabilitiesAsync(Local.Id, key, now.AddHours(1), Token))!.State(PrimaryCapability.JsonSchema));
        Assert.Null(await store.GetCapabilitiesAsync(Local.Id, "sha256:other", now, Token));
        Assert.Null(await store.GetCapabilitiesAsync(Local.Id, key, now.AddHours(25), Token));

        // A changed definition invalidates what was observed for the old one.
        await store.SaveProfileAsync(Local with { Model = "qwen3:8b" }, 1, Token);
        Assert.Null(await store.GetCapabilitiesAsync(Local.Id, key, now, Token));

        Assert.Equal("PROFILE_NOT_FOUND", (await Assert.ThrowsAsync<ChatStoreException>(() => store.SaveCapabilitiesAsync(Guid.NewGuid(), "sha256:none", report, Token))).Code);
    }

    [Fact]
    public async Task TheDatabaseHoldsTheVaultReferenceNeverTheSecret()
    {
        // The canary really is used: it authenticates a probe and a turn against a secured synthetic endpoint.
        using var directory = new TestDirectory();
        const string Canary = "canary-secret-in-vault-only-5e1f";
        var vault = new MemoryVault();
        vault.Write("remote-gateway", Canary);
        var (ca, caPem) = TestCertificates.Authority();
        using (ca)
        using (var leaf = TestCertificates.Leaf(ca, ip: System.Net.IPAddress.Loopback))
        {
            var model = SyntheticModel.Handler(PrimaryTransport.OpenAiCompatible);
            await using var server = new SyntheticPrimaryServer(r => r.Headers.GetValueOrDefault("Authorization") == "Bearer " + Canary ? model(r) : SyntheticResponse.Json("{}", 401), leaf);
            var profile = FrozenProfile.Freeze(PrimaryProfile.Create("Secured", PrimaryTransport.OpenAiCompatible, server.BaseUri, Kit.Model, 8192, 512)
                with
            { Auth = new PrimaryAuth("Authorization", "remote-gateway", "Bearer"), TrustRootsPem = [caPem] });
            await using (var store = ChatDatabase.Open(directory.Options()))
            {
                await store.SaveProfileAsync(profile.Profile, 0, Token);
                var report = await new CapabilityProber(TimeProvider.System).ProbeAsync(profile, vault.Read("remote-gateway"), null, Token);
                Assert.Equal(CapabilityState.ObservedWorking, report.State(PrimaryCapability.TextReply));
                await store.SaveCapabilitiesAsync(profile.Profile.Id, profile.Fingerprint, report, Token);
                var chat = await store.CreateChatAsync("secured", Token);
                var turn = await store.SendAsync(chat.Id, "secured-0001", null, "synthetic question", Token);
                using var client = PrimaryClients.Create(profile, vault, capabilities: report);
                var outcome = await new PrimaryTurnRunner(store, TimeProvider.System).RunAsync(client, PrimaryRequestPlan.Create(profile, report), turn, [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "synthetic question")], Token);
                Assert.Equal(MessageStatus.Completed, outcome.Status);

                // Scan while open too, so the WAL still holds the recent pages.
                AssertAbsent(directory, Canary);
            }

            Assert.All(server.Requests, r => Assert.Equal("Bearer " + Canary, r.Headers["Authorization"]));
        }

        AssertAbsent(directory, Canary);
        Assert.Equal(0L, new FileInfo(Path.Join(directory.Path, "instance.lock")).Length);
        Assert.Contains("remote-gateway", System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(directory.Database, Token)), StringComparison.Ordinal);

        // A definition with any unknown member (for example a smuggled "secret") is rejected, not ignored.
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize(
            """{"id":"6f9619ff-8b86-d011-b42d-00cf4fc964ff","name":"x","transport":"OpenAiCompatible","baseUri":"https://a.example/","chatPath":"v1/chat/completions","model":"m","contextTokens":4096,"maxOutputTokens":512,"secret":"sk-canary"}""",
            PrimaryJsonContext.Default.PrimaryProfile));
    }

    [Fact]
    public async Task NamesAreUniqueRegardlessOfCaseAndACachedReportMustMatchTheCurrentDefinition()
    {
        using var directory = new TestDirectory();
        await using var store = ChatDatabase.Open(directory.Options());
        await store.SaveProfileAsync(Local, 0, Token);
        Assert.Equal("NAME_TAKEN", (await Assert.ThrowsAsync<PrimaryProfileException>(() => store.SaveProfileAsync(Remote with { Name = "LOCAL ollama" }, 0, Token))).Code);

        // A probe started before an edit cannot store its report against the edited profile.
        var before = FrozenProfile.Freeze(Local).Fingerprint;
        await store.SaveProfileAsync(Local with { TrustRootsPem = [], Sampling = new PrimarySampling(Seed: 1) }, 1, Token);
        var now = DateTimeOffset.UtcNow;
        var report = new CapabilityReport("sha256:k", "d", Local.Model, null, "a", now, now.AddHours(1), []);
        Assert.Equal("PROFILE_CHANGED", (await Assert.ThrowsAsync<PrimaryProfileException>(() => store.SaveCapabilitiesAsync(Local.Id, before, report, Token))).Code);
    }

    private static void AssertAbsent(TestDirectory directory, string canary)
    {
        foreach (var file in Directory.EnumerateFiles(directory.Path, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "instance.lock"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(canary)) < 0, Path.GetFileName(file) + " holds the secret (UTF-8)");
            Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(canary)) < 0, Path.GetFileName(file) + " holds the secret (UTF-16)");
        }
    }

    private sealed class MemoryVault : ISecretVault
    {
        private readonly Dictionary<string, string> _secrets = [];

        public string? Read(string reference) => _secrets.GetValueOrDefault(reference);

        public void Write(string reference, string secret) => _secrets[reference] = secret;

        public bool Delete(string reference) => _secrets.Remove(reference);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheCredentialVaultRoundTripsASyntheticSecretAndDeletesIt()
    {
        var vault = new WindowsCredentialVault("Forum-test/" + Guid.NewGuid().ToString("N")[..12] + "/");
        const string Reference = "synthetic-endpoint";
        try
        {
            Assert.Null(vault.Read(Reference));
            vault.Write(Reference, "synthetic-secret-ünïcode-✓");
            Assert.Equal("synthetic-secret-ünïcode-✓", vault.Read(Reference));
            vault.Write(Reference, "rotated");
            Assert.Equal("rotated", vault.Read(Reference));
            Assert.Equal("SECRET_TOO_LONG", Assert.Throws<PrimaryEndpointException>(() => vault.Write(Reference, new string('x', 2000))).Code);
            Assert.Equal("AUTH_INVALID", Assert.Throws<PrimaryProfileException>(() => vault.Read("bad/../ref")).Code);
        }
        finally
        {
            vault.Delete(Reference);
        }

        Assert.Null(vault.Read(Reference));
        Assert.False(vault.Delete(Reference));
    }
}
