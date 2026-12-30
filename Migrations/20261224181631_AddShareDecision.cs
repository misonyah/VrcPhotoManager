using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VrcPhotoManager.Migrations
{
    /// <inheritdoc />
    public partial class AddShareDecision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "rating_by_user",
                table: "photos",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "share_decision",
                table: "photos",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "unsafe_score",
                table: "photos",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "rating_by_user",
                table: "photos");

            migrationBuilder.DropColumn(
                name: "share_decision",
                table: "photos");

            migrationBuilder.DropColumn(
                name: "unsafe_score",
                table: "photos");
        }
    }
}
