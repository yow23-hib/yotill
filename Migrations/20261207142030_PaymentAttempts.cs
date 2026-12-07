using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yotill.Migrations
{
    /// <inheritdoc />
    public partial class PaymentAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    PayerWallet = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    InputMint = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    InAmountRaw = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    InputDecimals = table.Column<int>(type: "int", nullable: false),
                    MinUsdcRaw = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    MessageHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    JupiterRequestId = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    Signature = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: true),
                    Error = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_Invoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalTable: "Invoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_InvoiceId_CreatedAt",
                table: "PaymentAttempts",
                columns: new[] { "InvoiceId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentAttempts");
        }
    }
}
