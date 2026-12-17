using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Forum.Platform.Storage.Migrations
{
    /// <inheritdoc />
    public partial class InitialChatHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Chats",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ActiveLeafId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    NextOrdinal = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Chats", x => x.Id);
                    table.CheckConstraint("CK_Chats_NextOrdinal", "\"NextOrdinal\" >= 0");
                    table.CheckConstraint("CK_Chats_Version", "\"Version\" >= 0");
                });

            migrationBuilder.CreateTable(
                name: "Messages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChatId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ParentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Ordinal = table.Column<long>(type: "INTEGER", nullable: false),
                    Depth = table.Column<int>(type: "INTEGER", nullable: false),
                    Role = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    TurnId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionOf = table.Column<Guid>(type: "TEXT", nullable: true),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Messages", x => x.Id);
                    table.CheckConstraint("CK_Messages_Content", "length(\"Content\") <= 1048576");
                    table.CheckConstraint("CK_Messages_Depth", "\"Depth\" >= 0");
                    table.CheckConstraint("CK_Messages_Role", "\"Role\" IN (1, 2)");
                    table.CheckConstraint("CK_Messages_Status", "\"Status\" BETWEEN 1 AND 5");
                    table.ForeignKey(
                        name: "FK_Messages_Chats_ChatId",
                        column: x => x.ChatId,
                        principalTable: "Chats",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Messages_Messages_ParentId",
                        column: x => x.ParentId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Messages_Messages_RevisionOf",
                        column: x => x.RevisionOf,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Turns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChatId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SendId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    UserMessageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AssistantMessageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RequestDigest = table.Column<string>(type: "TEXT", maxLength: 71, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Turns", x => x.Id);
                    table.CheckConstraint("CK_Turns_Kind", "\"Kind\" IN (1, 2, 3)");
                    table.ForeignKey(
                        name: "FK_Turns_Chats_ChatId",
                        column: x => x.ChatId,
                        principalTable: "Chats",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Turns_Messages_AssistantMessageId",
                        column: x => x.AssistantMessageId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Turns_Messages_UserMessageId",
                        column: x => x.UserMessageId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Chats_ActiveLeafId",
                table: "Chats",
                column: "ActiveLeafId");

            migrationBuilder.CreateIndex(
                name: "IX_Chats_UpdatedAt_Id",
                table: "Chats",
                columns: new[] { "UpdatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Messages_ChatId_Ordinal",
                table: "Messages",
                columns: new[] { "ChatId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Messages_ParentId_Ordinal",
                table: "Messages",
                columns: new[] { "ParentId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_Messages_RevisionOf",
                table: "Messages",
                column: "RevisionOf");

            migrationBuilder.CreateIndex(
                name: "IX_Messages_Streaming",
                table: "Messages",
                column: "Status",
                filter: "\"Status\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Turns_AssistantMessageId",
                table: "Turns",
                column: "AssistantMessageId");

            migrationBuilder.CreateIndex(
                name: "IX_Turns_ChatId_SendId",
                table: "Turns",
                columns: new[] { "ChatId", "SendId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Turns_UserMessageId",
                table: "Turns",
                column: "UserMessageId");

            migrationBuilder.AddForeignKey(
                name: "FK_Chats_Messages_ActiveLeafId",
                table: "Chats",
                column: "ActiveLeafId",
                principalTable: "Messages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Chats_Messages_ActiveLeafId",
                table: "Chats");

            migrationBuilder.DropTable(
                name: "Turns");

            migrationBuilder.DropTable(
                name: "Messages");

            migrationBuilder.DropTable(
                name: "Chats");
        }
    }
}
