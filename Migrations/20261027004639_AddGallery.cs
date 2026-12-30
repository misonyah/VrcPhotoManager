using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VrcPhotoManager.Migrations
{
    /// <inheritdoc />
    public partial class AddGallery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "uploaded_height",
                table: "photos",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "uploaded_width",
                table: "photos",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "gallery_uploads",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    kind = table.Column<string>(type: "TEXT", nullable: false),
                    content_key = table.Column<string>(type: "TEXT", nullable: true),
                    remote_id = table.Column<string>(type: "TEXT", nullable: false),
                    remote_url = table.Column<string>(type: "TEXT", nullable: false),
                    original_name = table.Column<string>(type: "TEXT", nullable: false),
                    size_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    width = table.Column<int>(type: "INTEGER", nullable: true),
                    height = table.Column<int>(type: "INTEGER", nullable: true),
                    last_export_generation = table.Column<long>(type: "INTEGER", nullable: true),
                    status = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    payload_json = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_gallery_uploads", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "gallery_placements",
                columns: table => new
                {
                    photo_id = table.Column<long>(type: "INTEGER", nullable: false),
                    room_index = table.Column<int>(type: "INTEGER", nullable: false),
                    slot = table.Column<int>(type: "INTEGER", nullable: false),
                    room_title = table.Column<string>(type: "TEXT", nullable: false),
                    sheet_upload_id = table.Column<long>(type: "INTEGER", nullable: true),
                    tile_x = table.Column<int>(type: "INTEGER", nullable: true),
                    tile_y = table.Column<int>(type: "INTEGER", nullable: true),
                    tile_w = table.Column<int>(type: "INTEGER", nullable: true),
                    tile_h = table.Column<int>(type: "INTEGER", nullable: true),
                    pack_upload_id = table.Column<long>(type: "INTEGER", nullable: true),
                    pack_entry = table.Column<int>(type: "INTEGER", nullable: true),
                    exported_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_gallery_placements", x => x.photo_id);
                    table.ForeignKey(
                        name: "FK_gallery_placements_gallery_uploads_pack_upload_id",
                        column: x => x.pack_upload_id,
                        principalTable: "gallery_uploads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_gallery_placements_gallery_uploads_sheet_upload_id",
                        column: x => x.sheet_upload_id,
                        principalTable: "gallery_uploads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_gallery_placements_photos_photo_id",
                        column: x => x.photo_id,
                        principalTable: "photos",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_gallery_placements_pack_upload_id",
                table: "gallery_placements",
                column: "pack_upload_id");

            migrationBuilder.CreateIndex(
                name: "IX_gallery_placements_sheet_upload_id",
                table: "gallery_placements",
                column: "sheet_upload_id");

            migrationBuilder.CreateIndex(
                name: "IX_gallery_uploads_content_key",
                table: "gallery_uploads",
                column: "content_key",
                unique: true,
                filter: "content_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_gallery_uploads_remote_id",
                table: "gallery_uploads",
                column: "remote_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "gallery_placements");

            migrationBuilder.DropTable(
                name: "gallery_uploads");

            migrationBuilder.DropColumn(
                name: "uploaded_height",
                table: "photos");

            migrationBuilder.DropColumn(
                name: "uploaded_width",
                table: "photos");
        }
    }
}
