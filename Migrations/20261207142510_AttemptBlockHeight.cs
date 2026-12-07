using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yotill.Migrations
{
    /// <inheritdoc />
    public partial class AttemptBlockHeight : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "LastValidBlockHeight",
                table: "PaymentAttempts",
                type: "decimal(20,0)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastValidBlockHeight",
                table: "PaymentAttempts");
        }
    }
}
