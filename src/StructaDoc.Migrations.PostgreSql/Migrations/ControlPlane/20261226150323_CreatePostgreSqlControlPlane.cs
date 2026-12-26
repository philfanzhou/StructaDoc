using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StructaDoc.Migrations.PostgreSql.Migrations.ControlPlane
{
    /// <inheritdoc />
    public partial class CreatePostgreSqlControlPlane : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "structadoc_control");

            migrationBuilder.CreateTable(
                name: "admin_users",
                schema: "structadoc_control",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    username = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                    normalized_username = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                    legacy_normalized_login = table.Column<string>(type: "character varying(320)", unicode: false, maxLength: 320, nullable: true),
                    display_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    password_hash = table.Column<string>(type: "character varying(1024)", unicode: false, maxLength: 1024, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    security_stamp = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_login_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_admin_users", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "service_audit_logs",
                schema: "structadoc_control",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    operator_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    operator_display_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    operator_source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    action = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    target_type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    target_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    outcome = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    client_ip = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    security_description = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    metadata_json = table.Column<string>(type: "character varying(262144)", maxLength: 262144, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_service_audit_logs", x => x.id);
                    table.CheckConstraint("ck_service_audit_logs_action_length", "action IS NULL OR octet_length(action) <= 800");
                    table.CheckConstraint("ck_service_audit_logs_client_ip_length", "client_ip IS NULL OR octet_length(client_ip) <= 256");
                    table.CheckConstraint("ck_service_audit_logs_correlation_id_length", "correlation_id IS NULL OR octet_length(correlation_id) <= 512");
                    table.CheckConstraint("ck_service_audit_logs_id_length", "id IS NULL OR octet_length(id) <= 144");
                    table.CheckConstraint("ck_service_audit_logs_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_service_audit_logs_metadata_json_length", "metadata_json IS NULL OR octet_length(metadata_json) <= 262144");
                    table.CheckConstraint("ck_service_audit_logs_operator_display_name_length", "operator_display_name IS NULL OR octet_length(operator_display_name) <= 1024");
                    table.CheckConstraint("ck_service_audit_logs_operator_id_length", "operator_id IS NULL OR octet_length(operator_id) <= 1024");
                    table.CheckConstraint("ck_service_audit_logs_operator_source_length", "operator_source IS NULL OR octet_length(operator_source) <= 400");
                    table.CheckConstraint("ck_service_audit_logs_security_description_length", "security_description IS NULL OR octet_length(security_description) <= 16000");
                    table.CheckConstraint("ck_service_audit_logs_target_id_length", "target_id IS NULL OR octet_length(target_id) <= 1024");
                    table.CheckConstraint("ck_service_audit_logs_target_type_length", "target_type IS NULL OR octet_length(target_type) <= 800");
                });

            migrationBuilder.CreateTable(
                name: "settings",
                schema: "structadoc_control",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(200)", unicode: false, maxLength: 200, nullable: false),
                    value = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "setup_claims",
                schema: "structadoc_control",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    administrator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claimed_from_address = table.Column<string>(type: "character varying(45)", unicode: false, maxLength: 45, nullable: false),
                    claimed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    acknowledged_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_setup_claims", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ux_admin_users_legacy_normalized_login",
                schema: "structadoc_control",
                table: "admin_users",
                column: "legacy_normalized_login",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_admin_users_normalized_username",
                schema: "structadoc_control",
                table: "admin_users",
                column: "normalized_username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_action_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "action", "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_operator_id_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "operator_id", "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_target_id_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "target_id", "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_target_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "target_type", "target_id", "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_service_audit_logs_target_type_occurred_at_utc_id",
                schema: "structadoc_control",
                table: "service_audit_logs",
                columns: new[] { "target_type", "occurred_at_utc", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_users",
                schema: "structadoc_control");

            migrationBuilder.DropTable(
                name: "service_audit_logs",
                schema: "structadoc_control");

            migrationBuilder.DropTable(
                name: "settings",
                schema: "structadoc_control");

            migrationBuilder.DropTable(
                name: "setup_claims",
                schema: "structadoc_control");
        }
    }
}
