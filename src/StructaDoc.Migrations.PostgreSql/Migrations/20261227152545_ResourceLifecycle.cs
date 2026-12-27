using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StructaDoc.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class ResourceLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "requested_by",
                table: "cleanup_jobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "storage_scope",
                table: "cleanup_jobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "resource_lifecycle",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(65)", unicode: false, maxLength: 65, nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    target_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    storage_ref = table.Column<string>(type: "text", nullable: true),
                    backup_ref = table.Column<string>(type: "text", nullable: true),
                    digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resource_lifecycle", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_resource_lifecycle_state_updated_utc",
                table: "resource_lifecycle",
                columns: new[] { "state", "updated_utc" });

            migrationBuilder.CreateIndex(
                name: "IX_resource_lifecycle_target_id",
                table: "resource_lifecycle",
                column: "target_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "resource_lifecycle");

            migrationBuilder.DropColumn(
                name: "requested_by",
                table: "cleanup_jobs");

            migrationBuilder.DropColumn(
                name: "storage_scope",
                table: "cleanup_jobs");
        }
    }
}
