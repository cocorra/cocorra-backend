using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cocorra.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddPrivateRoomLinksAndHostApproval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InviteToken",
                table: "Rooms",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequireHostApproval",
                table: "Rooms",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ShowInPublicFeed",
                table: "Rooms",
                type: "bit",
                nullable: false,
                defaultValue: true);

            // Private rooms created before link-only access were knock-and-approve; keep them
            // behind the host. Idempotent, so a re-run after a partial failure is harmless.
            migrationBuilder.Sql("UPDATE [Rooms] SET [RequireHostApproval] = 1 WHERE [IsPrivate] = 1 AND [RequireHostApproval] = 0;");

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_InviteToken",
                table: "Rooms",
                column: "InviteToken",
                unique: true,
                filter: "[InviteToken] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Rooms_InviteToken",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "InviteToken",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "RequireHostApproval",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "ShowInPublicFeed",
                table: "Rooms");
        }
    }
}
