using Forum.Core.Chats;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Forum.Platform.Storage;

/// <summary>
/// The authoritative private database (docs/DATA-MODEL.md). A fresh context per unit of work; never a singleton.
/// Times are Unix milliseconds so SQLite can index and compare them.
/// </summary>
public sealed class ForumDbContext(DbContextOptions<ForumDbContext> options) : DbContext(options)
{
    internal DbSet<ChatRow> Chats => Set<ChatRow>();

    internal DbSet<MessageRow> Messages => Set<MessageRow>();

    internal DbSet<TurnRow> Turns => Set<TurnRow>();

    internal DbSet<PrimaryProfileRow> PrimaryProfiles => Set<PrimaryProfileRow>();

    internal DbSet<CapabilityReportRow> CapabilityReports => Set<CapabilityReportRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<ChatRow>(chat =>
        {
            chat.ToTable("Chats", t =>
            {
                t.HasCheckConstraint("CK_Chats_Version", "\"Version\" >= 0");
                t.HasCheckConstraint("CK_Chats_NextOrdinal", "\"NextOrdinal\" >= 0");
            });
            chat.HasKey(c => c.Id);
            chat.Property(c => c.Title).IsRequired().HasMaxLength(ChatRules.MaxTitleLength);
            chat.Property(c => c.Version).IsConcurrencyToken();
            chat.HasIndex(c => new { c.UpdatedAt, c.Id });
            chat.HasOne<MessageRow>().WithMany().HasForeignKey(c => c.ActiveLeafId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MessageRow>(message =>
        {
            message.ToTable("Messages", t =>
            {
                t.HasCheckConstraint("CK_Messages_Role", "\"Role\" IN (1, 2)");
                t.HasCheckConstraint("CK_Messages_Status", "\"Status\" BETWEEN 1 AND 5");
                t.HasCheckConstraint("CK_Messages_Depth", "\"Depth\" >= 0");
                t.HasCheckConstraint("CK_Messages_Content", "length(\"Content\") <= " + ChatRules.MaxContentLength);
            });
            message.HasKey(m => m.Id);
            message.Property(m => m.Role).HasConversion<int>();
            message.Property(m => m.Status).HasConversion<int>();
            message.Property(m => m.Content).IsRequired();
            message.HasIndex(m => new { m.ChatId, m.Ordinal }).IsUnique();
            message.HasIndex(m => new { m.ParentId, m.Ordinal });
            message.HasIndex(m => m.Status).HasFilter("\"Status\" = 1").HasDatabaseName("IX_Messages_Streaming");
            message.HasOne<ChatRow>().WithMany().HasForeignKey(m => m.ChatId).OnDelete(DeleteBehavior.Cascade);
            message.HasOne<MessageRow>().WithMany().HasForeignKey(m => m.ParentId).OnDelete(DeleteBehavior.Restrict);
            message.HasOne<MessageRow>().WithMany().HasForeignKey(m => m.RevisionOf).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TurnRow>(turn =>
        {
            turn.ToTable("Turns", t => t.HasCheckConstraint("CK_Turns_Kind", "\"Kind\" IN (1, 2, 3)"));
            turn.HasKey(t => t.Id);
            turn.Property(t => t.SendId).IsRequired().HasMaxLength(ChatRules.MaxSendIdLength);
            turn.Property(t => t.Kind).HasConversion<int>();
            turn.Property(t => t.RequestDigest).IsRequired().HasMaxLength(71);
            turn.HasIndex(t => new { t.ChatId, t.SendId }).IsUnique();
            turn.HasOne<ChatRow>().WithMany().HasForeignKey(t => t.ChatId).OnDelete(DeleteBehavior.Cascade);
            turn.HasOne<MessageRow>().WithMany().HasForeignKey(t => t.UserMessageId).OnDelete(DeleteBehavior.Restrict);
            turn.HasOne<MessageRow>().WithMany().HasForeignKey(t => t.AssistantMessageId).OnDelete(DeleteBehavior.Restrict);
        });

        // Primary profile registry (F11). The definition is the validated profile as JSON; it holds a vault
        // reference for any secret, never the secret.
        modelBuilder.Entity<PrimaryProfileRow>(profile =>
        {
            profile.ToTable("PrimaryProfiles", t =>
            {
                t.HasCheckConstraint("CK_PrimaryProfiles_Version", "\"Version\" >= 1");
                t.HasCheckConstraint("CK_PrimaryProfiles_Definition", "length(\"Definition\") <= " + PrimaryProfileRow.MaxDefinitionLength);
            });
            profile.HasKey(p => p.Id);
            // Names are unique regardless of case, so "Local" and "local" cannot both exist.
            profile.Property(p => p.Name).IsRequired().HasMaxLength(Forum.Core.Primary.PrimaryProfileRules.MaxNameLength).UseCollation("NOCASE");
            profile.Property(p => p.Definition).IsRequired();
            profile.Property(p => p.Fingerprint).IsRequired().HasMaxLength(71);
            profile.Property(p => p.Version).IsConcurrencyToken();
            profile.HasIndex(p => p.Name).IsUnique();
        });

        // Capability cache: one report per profile and cache key, expiring.
        modelBuilder.Entity<CapabilityReportRow>(report =>
        {
            report.ToTable("CapabilityReports", t => t.HasCheckConstraint("CK_CapabilityReports_Report", "length(\"Report\") <= " + CapabilityReportRow.MaxReportLength));
            report.HasKey(r => new { r.ProfileId, r.CacheKey });
            report.Property(r => r.CacheKey).HasMaxLength(71);
            report.Property(r => r.Report).IsRequired();
            report.HasIndex(r => new { r.ProfileId, r.ExpiresAt });
            report.HasOne<PrimaryProfileRow>().WithMany().HasForeignKey(r => r.ProfileId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

internal sealed class ChatRow
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public Guid? ActiveLeafId { get; set; }

    /// <summary>Application-managed concurrency token; SQLite has no rowversion.</summary>
    public long Version { get; set; }

    public long NextOrdinal { get; set; }

    public long CreatedAt { get; set; }

    public long UpdatedAt { get; set; }
}

internal sealed class MessageRow
{
    public Guid Id { get; set; }

    public Guid ChatId { get; set; }

    public Guid? ParentId { get; set; }

    public long Ordinal { get; set; }

    public int Depth { get; set; }

    public MessageRole Role { get; set; }

    public MessageStatus Status { get; set; }

    public Guid TurnId { get; set; }

    public Guid? RevisionOf { get; set; }

    public string Content { get; set; } = string.Empty;

    public long CreatedAt { get; set; }

    public long UpdatedAt { get; set; }
}

internal sealed class TurnRow
{
    public Guid Id { get; set; }

    public Guid ChatId { get; set; }

    public string SendId { get; set; } = string.Empty;

    public TurnKind Kind { get; set; }

    public Guid UserMessageId { get; set; }

    public Guid AssistantMessageId { get; set; }

    public string RequestDigest { get; set; } = string.Empty;

    public long CreatedAt { get; set; }
}

internal sealed class PrimaryProfileRow
{
    public const int MaxDefinitionLength = 64 * 1024;

    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Definition { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public long Version { get; set; }

    public long CreatedAt { get; set; }

    public long UpdatedAt { get; set; }
}

internal sealed class CapabilityReportRow
{
    public const int MaxReportLength = 256 * 1024;

    public Guid ProfileId { get; set; }

    public string CacheKey { get; set; } = string.Empty;

    public string Report { get; set; } = string.Empty;

    public long ObservedAt { get; set; }

    public long ExpiresAt { get; set; }
}

/// <summary>Design-time factory for <c>dotnet ef migrations</c>; never used at run time.</summary>
internal sealed class ForumDbContextDesignFactory : IDesignTimeDbContextFactory<ForumDbContext>
{
    public ForumDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ForumDbContext>().UseSqlite("Data Source=forum-design.db").Options);
}
