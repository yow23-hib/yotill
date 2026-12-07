using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yotill.Migrations
{
    /// <inheritdoc />
    public partial class InitialInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Merchants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    SettlementWallet = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    DashboardTokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Merchants", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Invoices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MerchantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MerchantName = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SettlementWallet = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    SettlementTokenAccount = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    UsdcMint = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    NgnAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    UsdcAmount = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    RateNgnPerUsdc = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    TxSignature = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: true),
                    PayerWallet = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: true),
                    PaidTokenMint = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: true),
                    PaidTokenAmount = table.Column<decimal>(type: "decimal(38,12)", precision: 38, scale: 12, nullable: true),
                    UsdcReceived = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: true),
                    SubmittedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FailureReason = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invoices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Invoices_Merchants_MerchantId",
                        column: x => x.MerchantId,
                        principalTable: "Merchants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_MerchantId_CreatedAt",
                table: "Invoices",
                columns: new[] { "MerchantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TxSignature",
                table: "Invoices",
                column: "TxSignature",
                unique: true,
                filter: "[TxSignature] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Merchants_DashboardTokenHash",
                table: "Merchants",
                column: "DashboardTokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Invoices");

            migrationBuilder.DropTable(
                name: "Merchants");
        }
    }
}
