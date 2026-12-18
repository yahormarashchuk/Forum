using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Forum.Platform.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddPrimaryProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrimaryProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false, collation: "NOCASE"),
                    Definition = table.Column<string>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 71, nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrimaryProfiles", x => x.Id);
                    table.CheckConstraint("CK_PrimaryProfiles_Definition", "length(\"Definition\") <= 65536");
                    table.CheckConstraint("CK_PrimaryProfiles_Version", "\"Version\" >= 1");
                });

            migrationBuilder.CreateTable(
                name: "CapabilityReports",
                columns: table => new
                {
                    ProfileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CacheKey = table.Column<string>(type: "TEXT", maxLength: 71, nullable: false),
                    Report = table.Column<string>(type: "TEXT", nullable: false),
                    ObservedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CapabilityReports", x => new { x.ProfileId, x.CacheKey });
                    table.CheckConstraint("CK_CapabilityReports_Report", "length(\"Report\") <= 262144");
                    table.ForeignKey(
                        name: "FK_CapabilityReports_PrimaryProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "PrimaryProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CapabilityReports_ProfileId_ExpiresAt",
                table: "CapabilityReports",
                columns: new[] { "ProfileId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PrimaryProfiles_Name",
                table: "PrimaryProfiles",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CapabilityReports");

            migrationBuilder.DropTable(
                name: "PrimaryProfiles");
        }
    }
}
