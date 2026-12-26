using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocuMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeveloperWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_file_hash_sha256",
                table: "documents");

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "documents",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateTable(
                name: "developers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    owner_token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_developers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "daily_usage",
                columns: table => new
                {
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    requests = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_usage", x => new { x.developer_id, x.day });
                    table.ForeignKey(
                        name: "FK_daily_usage_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "developer_keys",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_developer_keys", x => x.id);
                    table.ForeignKey(
                        name: "FK_developer_keys_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_file_hash_sha256",
                table: "documents",
                columns: new[] { "tenant_id", "file_hash_sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_developer_keys_developer_id",
                table: "developer_keys",
                column: "developer_id");

            migrationBuilder.CreateIndex(
                name: "IX_developer_keys_token_hash",
                table: "developer_keys",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_developers_owner_token_hash",
                table: "developers",
                column: "owner_token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Removing tenant IDs would expose developer uploads in the anonymous local workspace.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM documents WHERE tenant_id <> '00000000-0000-0000-0000-000000000000') THEN
                        RAISE EXCEPTION 'Move developer documents out of this database before downgrading.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "daily_usage");

            migrationBuilder.DropTable(
                name: "developer_keys");

            migrationBuilder.DropTable(
                name: "developers");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_file_hash_sha256",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "documents");

            migrationBuilder.CreateIndex(
                name: "IX_documents_file_hash_sha256",
                table: "documents",
                column: "file_hash_sha256",
                unique: true);
        }
    }
}
