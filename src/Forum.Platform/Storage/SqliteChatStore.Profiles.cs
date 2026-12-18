using System.Collections.Immutable;
using System.Text.Json;
using Forum.Core.Chats;
using Forum.Core.Primary;
using Microsoft.EntityFrameworkCore;

namespace Forum.Platform.Storage;

/// <summary>Primary profile registry and capability cache (F11) on the private database.</summary>
public sealed partial class SqliteChatStore
{
    public Task<StoredProfile> SaveProfileAsync(PrimaryProfile profile, long expectedVersion, CancellationToken cancellationToken = default)
    {
        // Validation (and the fingerprint) happen before the write; an invalid profile never reaches the database.
        var frozen = FrozenProfile.Freeze(profile);
        var definition = JsonSerializer.Serialize(frozen.Profile, PrimaryJsonContext.Default.PrimaryProfile);
        if (definition.Length > PrimaryProfileRow.MaxDefinitionLength)
        {
            throw new PrimaryProfileException("PROFILE_TOO_LARGE");
        }

        return Write(
            (context, now) =>
            {
                var row = context.PrimaryProfiles.SingleOrDefault(p => p.Id == frozen.Profile.Id);
                if ((row?.Version ?? 0) != expectedVersion)
                {
                    throw new PrimaryProfileException("VERSION_CONFLICT");
                }

                if (context.PrimaryProfiles.Any(p => p.Name == frozen.Profile.Name && p.Id != frozen.Profile.Id))
                {
                    throw new PrimaryProfileException("NAME_TAKEN");
                }

                if (row is null)
                {
                    row = new PrimaryProfileRow { Id = frozen.Profile.Id, CreatedAt = now };
                    context.PrimaryProfiles.Add(row);
                }
                else if (row.Fingerprint != frozen.Fingerprint)
                {
                    // Any change of destination, model, auth scope or settings expires cached observations.
                    context.CapabilityReports.Where(r => r.ProfileId == row.Id).ExecuteDelete();
                }

                row.Name = frozen.Profile.Name;
                row.Definition = definition;
                row.Fingerprint = frozen.Fingerprint;
                row.Version = expectedVersion + 1;
                row.UpdatedAt = now;
                return new StoredProfile(frozen.Profile, row.Version, row.Fingerprint, DateTimeOffset.FromUnixTimeMilliseconds(now));
            },
            cancellationToken);
    }

    public Task<StoredProfile?> GetProfileAsync(Guid id, CancellationToken cancellationToken = default) =>
        Read(context => context.PrimaryProfiles.AsNoTracking().SingleOrDefault(p => p.Id == id) is { } row ? ToStored(row) : null, cancellationToken);

    public Task<ImmutableArray<StoredProfile>> ListProfilesAsync(CancellationToken cancellationToken = default) =>
        Read(context => context.PrimaryProfiles.AsNoTracking().OrderBy(p => p.Name).AsEnumerable().Select(ToStored).ToImmutableArray(), cancellationToken);

    public Task<bool> DeleteProfileAsync(Guid id, CancellationToken cancellationToken = default) =>
        Write((context, _) => context.PrimaryProfiles.Where(p => p.Id == id).ExecuteDelete() > 0, cancellationToken);

    public Task SaveCapabilitiesAsync(Guid profileId, string expectedFingerprint, CapabilityReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        var json = JsonSerializer.Serialize(report, PrimaryJsonContext.Default.CapabilityReport);
        if (json.Length > CapabilityReportRow.MaxReportLength)
        {
            throw new PrimaryProfileException("REPORT_TOO_LARGE");
        }

        return Write(
            (context, now) =>
            {
                var fingerprint = context.PrimaryProfiles.Where(p => p.Id == profileId).Select(p => p.Fingerprint).SingleOrDefault()
                    ?? throw new ChatStoreException("PROFILE_NOT_FOUND");
                if (fingerprint != expectedFingerprint)
                {
                    throw new PrimaryProfileException("PROFILE_CHANGED");
                }

                context.CapabilityReports.Where(r => r.ProfileId == profileId && (r.ExpiresAt <= now || r.CacheKey == report.CacheKey)).ExecuteDelete();
                context.CapabilityReports.Add(new CapabilityReportRow
                {
                    ProfileId = profileId,
                    CacheKey = report.CacheKey,
                    Report = json,
                    ObservedAt = report.ObservedAt.ToUnixTimeMilliseconds(),
                    ExpiresAt = report.ExpiresAt.ToUnixTimeMilliseconds(),
                });
                return true;
            },
            cancellationToken);
    }

    public Task<CapabilityReport?> GetCapabilitiesAsync(Guid profileId, string cacheKey, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var at = now.ToUnixTimeMilliseconds();
        return Read(
            context => context.CapabilityReports.AsNoTracking().SingleOrDefault(r => r.ProfileId == profileId && r.CacheKey == cacheKey && r.ObservedAt <= at && r.ExpiresAt > at) is { } row
                ? JsonSerializer.Deserialize(row.Report, PrimaryJsonContext.Default.CapabilityReport)
                : null,
            cancellationToken);
    }

    private static StoredProfile ToStored(PrimaryProfileRow row) =>
        new(JsonSerializer.Deserialize(row.Definition, PrimaryJsonContext.Default.PrimaryProfile)!, row.Version, row.Fingerprint, DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt));
}
