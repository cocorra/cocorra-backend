using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Cocorra.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddRoomCategories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CategoryId",
                table: "Rooms",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RoomCategories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    NameAr = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NameEn = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NormalizedNameAr = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NormalizedNameEn = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RoomCategories", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "RoomCategories",
                columns: new[] { "Id", "CreatedAt", "IsActive", "NameAr", "NameEn", "NormalizedNameAr", "NormalizedNameEn", "SortOrder", "UpdatedAt" },
                values: new object[,]
                {
                    { 1, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "العلاقات", "Relationships", "العلاقات", "relationships", 1, null },
                    { 2, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "الصحة النفسية", "Mental Health", "الصحه النفسيه", "mental health", 2, null },
                    { 3, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "أخرى", "Others", "اخري", "others", 3, null }
                });

            // Batched and idempotent: legacy rooms may hold Category = 0 or other undefined values.
            migrationBuilder.Sql(@"
WHILE 1 = 1
BEGIN
    UPDATE TOP (5000) [Rooms]
    SET [CategoryId] = CASE WHEN [Category] IN (1, 2, 3) THEN [Category] ELSE 3 END
    WHERE [CategoryId] IS NULL;

    IF @@ROWCOUNT = 0 BREAK;
END;");

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_CategoryId",
                table: "Rooms",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "UX_RoomCategories_NormalizedNameAr",
                table: "RoomCategories",
                column: "NormalizedNameAr",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_RoomCategories_NormalizedNameEn",
                table: "RoomCategories",
                column: "NormalizedNameEn",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Rooms_RoomCategories_CategoryId",
                table: "Rooms",
                column: "CategoryId",
                principalTable: "RoomCategories",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Rooms_RoomCategories_CategoryId",
                table: "Rooms");

            migrationBuilder.DropTable(
                name: "RoomCategories");

            migrationBuilder.DropIndex(
                name: "IX_Rooms_CategoryId",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "CategoryId",
                table: "Rooms");
        }
    }
}
