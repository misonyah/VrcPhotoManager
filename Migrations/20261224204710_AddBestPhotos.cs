using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VrcPhotoManager.Migrations
{
    /// <inheritdoc />
    public partial class AddBestPhotos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "moment_choices",
                columns: table => new
                {
                    photo_id = table.Column<long>(type: "INTEGER", nullable: false),
                    choice_id = table.Column<string>(type: "TEXT", nullable: false),
                    kept = table.Column<bool>(type: "INTEGER", nullable: false),
                    decided_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_moment_choices", x => x.photo_id);
                    table.ForeignKey(
                        name: "FK_moment_choices_photos_photo_id",
                        column: x => x.photo_id,
                        principalTable: "photos",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "photo_analysis",
                columns: table => new
                {
                    photo_id = table.Column<long>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    faces = table.Column<int>(type: "INTEGER", nullable: false),
                    smile = table.Column<double>(type: "REAL", nullable: false),
                    eyes_closed = table.Column<double>(type: "REAL", nullable: false),
                    camera = table.Column<double>(type: "REAL", nullable: false),
                    cut_off = table.Column<double>(type: "REAL", nullable: false),
                    gesture = table.Column<double>(type: "REAL", nullable: false),
                    menu = table.Column<double>(type: "REAL", nullable: false),
                    sharpness = table.Column<double>(type: "REAL", nullable: false),
                    brightness = table.Column<double>(type: "REAL", nullable: false),
                    tags = table.Column<byte[]>(type: "BLOB", nullable: false),
                    layout = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_photo_analysis", x => x.photo_id);
                    table.ForeignKey(
                        name: "FK_photo_analysis_photos_photo_id",
                        column: x => x.photo_id,
                        principalTable: "photos",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "moment_choices");

            migrationBuilder.DropTable(
                name: "photo_analysis");
        }
    }
}
