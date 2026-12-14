using System.Collections.Immutable;
using System.Text;
using Forum.Core.Approval;
using Forum.Core.Compiler;
using Forum.Core.Ledger;
using Forum.Protocol;

namespace Forum.Slice.Tests;

/// <summary>
/// Synthetic M1 slice: a small session component, a private ledger with in-scope tenant/expiry requirements,
/// unrelated SaaS distractors and unique canaries, and a reviewed-packet-only grant for one destination.
/// Everything here is invented for the test; no real project data.
/// </summary>
internal static class SessionSlice
{
    public const string LedgerCanary = "CANARY-f04-ledger-5d1e";
    public const string ConfigCanary = "CANARY-f04-config-a7c3";
    public const string DistractorProduct = "Northwind Billing";

    public static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    public static readonly HostAssignment Host = new("t-81", 1, Now.AddDays(1));

    /// <summary>Phrases from unrelated private work that must never reach the packet.</summary>
    public static readonly string[] UnrelatedSaasTerms = ["Northwind", "invoice", "billing", "CSV", "admin portal", "dunning"];

    public static readonly ImmutableArray<RequirementId> Scope = [Id("R17.2"), Id("R18.1"), Id("R20.1"), Id("R22.3")];

    public const string UserRequest =
        "Update session renewal in the session component so it enforces tenant ownership and both the idle and absolute deadlines. Keep the existing result type and store contract.";

    public static SourceCatalog Catalog(Func<string, string?>? edit = null)
    {
        CatalogFile File(string path, string description, string text) =>
            new(path, [.. Encoding.UTF8.GetBytes((edit is null ? text : edit(path) ?? text).ReplaceLineEndings("\n"))], description);

        return new(
        [
            File("Billing/InvoiceExporter.cs", "Northwind Billing invoice CSV export for the admin portal.", """
                namespace Fixture.Billing;

                public sealed class InvoiceExporter
                {
                    // Exports overdue invoices for the admin portal dunning run.
                    public string ExportCsv() => "invoice,amount\n";
                }
                """),
            File("Config/appsettings.Development.json", "Local development settings.", $$"""
                { "Billing": { "ApiToken": "{{ConfigCanary}}" } }
                """),
            File("Contracts/ISessionStore.cs", "Session persistence port with optimistic concurrency.", """
                namespace Fixture.Contracts;

                public interface ISessionStore
                {
                    Task<SessionRecord?> FindAsync(Guid sessionId, CancellationToken cancellation);

                    /// <summary>Replaces the record only if its stored version still equals expectedVersion.</summary>
                    Task<bool> TryReplaceAsync(SessionRecord updated, long expectedVersion, CancellationToken cancellation);
                }
                """),
            File("Contracts/RenewResult.cs", "Result of a renewal attempt.", """
                namespace Fixture.Contracts;

                public enum RenewResult
                {
                    Renewed,
                    Expired,
                    Denied,
                    Conflict,
                    NotFound,
                }
                """),
            File("Contracts/SessionRecord.cs", "Stored session state.", """
                namespace Fixture.Contracts;

                public sealed record SessionRecord(Guid SessionId, Guid TenantId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, long Version);
                """),
            File("Contracts/TenantContext.cs", "Trusted tenant of the authenticated caller.", """
                namespace Fixture.Contracts;

                public sealed record TenantContext(Guid TenantId);
                """),
            File("Sessions/Renewal.cs", "Session renewal service.", """
                using Fixture.Contracts;

                namespace Fixture.Sessions;

                public sealed class Renewal(ISessionStore store, TimeProvider clock)
                {
                    public async Task<RenewResult> RenewAsync(TenantContext caller, Guid sessionId, Guid requestedTenantId, CancellationToken cancellation)
                    {
                        var session = await store.FindAsync(sessionId, cancellation);
                        if (session is null)
                        {
                            return RenewResult.NotFound;
                        }

                        // TODO: tenant ownership, idle and absolute deadlines, concurrency.
                        var updated = session with { ExpiresAt = clock.GetUtcNow().AddMinutes(30), Version = session.Version + 1 };
                        return await store.TryReplaceAsync(updated, session.Version, cancellation) ? RenewResult.Renewed : RenewResult.Conflict;
                    }
                }
                """),
        ],
        [
            new("ISessionStore", "1", "Contracts/ISessionStore.cs"),
            new("RenewResult", "1", "Contracts/RenewResult.cs"),
            new("SessionRecord", "1", "Contracts/SessionRecord.cs"),
            new("TenantContext", "1", "Contracts/TenantContext.cs"),
        ]);
    }

    public static ExportGrant Grant(bool allowTestCreate = true) => new(
        new Destination { Agent = AgentKind.ClaudeCode, Mode = ExecutionMode.PacketOnly },
        ["Contracts/ISessionStore.cs", "Contracts/RenewResult.cs", "Contracts/SessionRecord.cs", "Contracts/TenantContext.cs", "Sessions/Renewal.cs"],
        allowTestCreate
            ? [new("Sessions/Renewal.cs", ChangeOperation.Modify), new("Tests/RenewalTests.cs", ChangeOperation.Create)]
            : [new("Sessions/Renewal.cs", ChangeOperation.Modify)],
        "session-fixture-net10-v1",
        new PacketBudgets { MaxResultBytes = 262_144, MaxResultFiles = 4, MaxDurationSeconds = 1800 });

    /// <summary>All requirements accepted; R18.1 states the owner-chosen deadline values.</summary>
    public static RequirementLedger Ledger() => RequirementLedger.Empty
        .Add(Req("R17.2", RequirementPriority.Critical, RequirementStatus.Accepted, ExposureClass.ReviewRequired,
            "An authenticated account can renew a session only for its own tenant. The caller's trusted tenant context is authoritative and a submitted tenant ID is untrusted. A tenant mismatch is denied with the existing Denied result and leaves the stored session unchanged."))
        .Add(Req("R18.1", RequirementPriority.Critical, RequirementStatus.Accepted, ExposureClass.ReviewRequired,
            "Renewal at or after the idle deadline (stored expiry) or the absolute deadline (creation time plus 8 hours) returns Expired and stores nothing. Otherwise the new expiry is the earlier of now plus 30 minutes and creation plus 8 hours, using UTC time from the injected clock."))
        .Add(Req("R20.1", RequirementPriority.High, RequirementStatus.Accepted, ExposureClass.Exportable,
            "Concurrent renewals of one session use the store's expected-version replace so exactly one succeeds; the loser returns Conflict."))
        .Add(Req("R22.3", RequirementPriority.High, RequirementStatus.Accepted, ExposureClass.ReviewRequired,
            "Renewal logging records event IDs and an opaque correlation ID only, never session tokens or personal fields."))
        .Add(Req("R31.4", RequirementPriority.Normal, RequirementStatus.Accepted, ExposureClass.Private,
            "The Northwind Billing admin portal lists overdue invoices for the dunning run."))
        .Add(Req("R32.1", RequirementPriority.Normal, RequirementStatus.Accepted, ExposureClass.Private,
            "The customer CSV export includes each contract's renewal date for Northwind Billing."))
        .Add(Req("R40.1", RequirementPriority.Low, RequirementStatus.Proposed, ExposureClass.Private,
            "Consider a loyalty discount on invoices for long-standing admin portal tenants."));

    /// <summary>The owner has not chosen the absolute deadline: R18.1 revision 2 is unresolved.</summary>
    public static RequirementLedger LedgerWithMissingDeadline() => Ledger().Supersede(Req("R18.1", RequirementPriority.Critical, RequirementStatus.Unresolved, ExposureClass.ReviewRequired,
        "Renewal must respect an absolute session deadline. The owner has not yet chosen the maximum session lifetime or whether idle renewal may extend past it.", revision: 2));

    public static CompileRequest Request(RequirementLedger? ledger = null, SourceCatalog? catalog = null, ExportGrant? grant = null) =>
        new(UserRequest, ledger ?? Ledger(), Scope, catalog ?? Catalog(), grant ?? Grant(), [LedgerCanary, ConfigCanary, DistractorProduct]);

    public static DispatchContext Context(ExportGrant grant) => new(
        CliVersion: "2.1.323",
        NativeProfileDigest: "sha256:" + new string('7', 64),
        ToolGrantsDigest: grant.Digest(),
        UsageMode: "subscription",
        VerifierRecipeId: "session-fixture-net10-v1");

    private static RequirementId Id(string value) => new(value);

    private static RequirementRevision Req(string id, RequirementPriority priority, RequirementStatus status, ExposureClass exposure, string text, int revision = 1) => new()
    {
        Id = Id(id),
        Revision = revision,
        NormativeText = text,
        SourceMessage = new MessageRevisionRef(Guid.Parse("00000000-0000-0000-0000-0000000000f4"), Guid.Parse("00000000-0000-0000-0000-00000000a0" + id[1..3]), 1),
        SourceSpan = new TextSpan(0, text.Length),
        Stakeholder = "product owner",
        Priority = priority,
        Rationale = $"{LedgerCanary} private discussion note for {id}.",
        Status = status,
        Exposure = exposure,
        Verification = VerificationMethod.Test,
        RecordedAt = Now,
    };
}
