using Microsoft.EntityFrameworkCore.Migrations;
using WalletPK.Ledger.Infrastructure.Persistence.Sql;

#nullable disable

namespace WalletPK.Ledger.Infrastructure.Persistence.Migrations
{
    /// <summary>The Ledger's runtime role may add to history but never change it (M16.2, see LedgerDatabaseGuards.LimitAppRole).</summary>
    public partial class LimitAppRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LedgerDatabaseGuards.LimitAppRole);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing: giving the runtime role back the right to rewrite history is never wanted.
        }
    }
}
