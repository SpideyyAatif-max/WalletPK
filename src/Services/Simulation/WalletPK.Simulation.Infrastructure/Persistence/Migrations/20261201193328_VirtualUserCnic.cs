using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WalletPK.Simulation.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class VirtualUserCnic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "cnic",
                table: "virtual_users",
                type: "character varying(13)",
                maxLength: 13,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cnic",
                table: "virtual_users");
        }
    }
}
