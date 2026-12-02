using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WalletPK.Ledger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InvariantHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "invariant_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    healthy = table.Column<bool>(type: "boolean", nullable: false),
                    duration_milliseconds = table.Column<long>(type: "bigint", nullable: false),
                    trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    requested_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    failed = table.Column<string[]>(type: "text[]", nullable: false),
                    check_count = table.Column<int>(type: "integer", nullable: false),
                    checks = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_invariant_runs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_invariant_runs_checked_at",
                table: "invariant_runs",
                column: "checked_at",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_invariant_runs_violations",
                table: "invariant_runs",
                column: "checked_at",
                descending: new bool[0],
                filter: "NOT healthy");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "invariant_runs");
        }
    }
}
