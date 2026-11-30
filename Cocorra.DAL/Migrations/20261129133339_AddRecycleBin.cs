using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cocorra.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddRecycleBin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WordDictionaryEntries_NormalizedTerm_MatchType",
                table: "WordDictionaryEntries");

            migrationBuilder.AddColumn<string>(
                name: "DeleteReason",
                table: "WordDictionaryEntries",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "WordDictionaryEntries",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DeletedById",
                table: "WordDictionaryEntries",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "WordDictionaryEntries",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "DeleteReason",
                table: "TextRoomSchedules",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "TextRoomSchedules",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DeletedById",
                table: "TextRoomSchedules",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "TextRoomSchedules",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "DeleteReason",
                table: "TextRoomMessages",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WordDictionaryEntries_IsDeleted_DeletedAt",
                table: "WordDictionaryEntries",
                columns: new[] { "IsDeleted", "DeletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WordDictionaryEntries_NormalizedTerm_MatchType",
                table: "WordDictionaryEntries",
                columns: new[] { "NormalizedTerm", "MatchType" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_TextRoomSchedules_IsDeleted_DeletedAt",
                table: "TextRoomSchedules",
                columns: new[] { "IsDeleted", "DeletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TextRoomMessages_IsDeleted_DeletedAt",
                table: "TextRoomMessages",
                columns: new[] { "IsDeleted", "DeletedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WordDictionaryEntries_IsDeleted_DeletedAt",
                table: "WordDictionaryEntries");

            migrationBuilder.DropIndex(
                name: "IX_WordDictionaryEntries_NormalizedTerm_MatchType",
                table: "WordDictionaryEntries");

            migrationBuilder.DropIndex(
                name: "IX_TextRoomSchedules_IsDeleted_DeletedAt",
                table: "TextRoomSchedules");

            migrationBuilder.DropIndex(
                name: "IX_TextRoomMessages_IsDeleted_DeletedAt",
                table: "TextRoomMessages");

            migrationBuilder.DropColumn(
                name: "DeleteReason",
                table: "WordDictionaryEntries");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "WordDictionaryEntries");

            migrationBuilder.DropColumn(
                name: "DeletedById",
                table: "WordDictionaryEntries");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "WordDictionaryEntries");

            migrationBuilder.DropColumn(
                name: "DeleteReason",
                table: "TextRoomSchedules");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "TextRoomSchedules");

            migrationBuilder.DropColumn(
                name: "DeletedById",
                table: "TextRoomSchedules");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "TextRoomSchedules");

            migrationBuilder.DropColumn(
                name: "DeleteReason",
                table: "TextRoomMessages");

            migrationBuilder.CreateIndex(
                name: "IX_WordDictionaryEntries_NormalizedTerm_MatchType",
                table: "WordDictionaryEntries",
                columns: new[] { "NormalizedTerm", "MatchType" },
                unique: true);
        }
    }
}
