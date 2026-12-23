using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.IdentityOrganization.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PlanPaymentDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "payment_paid_at_utc",
                schema: "identity",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "payment_received_amount",
                schema: "identity",
                table: "tenants",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "payment_transaction_ref",
                schema: "identity",
                table: "tenants",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "payment_paid_at_utc",
                schema: "identity",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "payment_received_amount",
                schema: "identity",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "payment_transaction_ref",
                schema: "identity",
                table: "tenants");
        }
    }
}
