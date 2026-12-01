using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WalletPK.Identity.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeviceSimChangeAndReport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "reported_at",
                table: "devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sim_changed_at",
                table: "devices",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reported_at",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "sim_changed_at",
                table: "devices");
        }
    }
}
