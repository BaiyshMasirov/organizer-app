using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace organaizer.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LinkLoanRepayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LoanId",
                table: "Operations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "LoanInterestAmount",
                table: "Operations",
                type: "numeric(24,8)",
                precision: 24,
                scale: 8,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "LoanPrincipalRepaid",
                table: "Operations",
                type: "numeric(24,8)",
                precision: 24,
                scale: 8,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_Operations_LoanId",
                table: "Operations",
                column: "LoanId");

            migrationBuilder.AddForeignKey(
                name: "FK_Operations_Operations_LoanId",
                table: "Operations",
                column: "LoanId",
                principalTable: "Operations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Operations_Operations_LoanId",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "IX_Operations_LoanId",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "LoanId",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "LoanInterestAmount",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "LoanPrincipalRepaid",
                table: "Operations");
        }
    }
}
