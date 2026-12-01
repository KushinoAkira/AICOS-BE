using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.Payments.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PaymentsBankQrSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "bank_qr_payload",
                schema: "payment",
                table: "session_bill_attempts",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "bank_qr_payload",
                schema: "payment",
                table: "payments",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "bank_qr_payload",
                schema: "payment",
                table: "session_bill_attempts");

            migrationBuilder.DropColumn(
                name: "bank_qr_payload",
                schema: "payment",
                table: "payments");
        }
    }
}
