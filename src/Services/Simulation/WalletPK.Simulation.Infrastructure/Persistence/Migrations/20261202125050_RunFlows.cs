using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WalletPK.Simulation.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RunFlows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "flows",
                table: "simulation_runs",
                type: "jsonb",
                nullable: false,
                // Reports made before M14.D have no flows.
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "flows",
                table: "simulation_runs");
        }
    }
}
