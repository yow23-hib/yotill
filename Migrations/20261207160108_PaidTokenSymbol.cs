using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yotill.Migrations
{
    /// <inheritdoc />
    public partial class PaidTokenSymbol : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InputSymbol",
                table: "PaymentAttempts",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaidTokenSymbol",
                table: "Invoices",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InputSymbol",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "PaidTokenSymbol",
                table: "Invoices");
        }
    }
}
