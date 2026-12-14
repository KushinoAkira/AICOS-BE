using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.ReportingAnalytics.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderFactInsights : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_facts_amounts",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.AddColumn<string>(
                name: "cancel_reason",
                schema: "reporting",
                table: "order_facts",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "cancelled_amount",
                schema: "reporting",
                table: "order_facts",
                type: "numeric(18,0)",
                precision: 18,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "discount_amount",
                schema: "reporting",
                table: "order_facts",
                type: "numeric(18,0)",
                precision: 18,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "items",
                schema: "reporting",
                table: "order_facts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "promotion_code",
                schema: "reporting",
                table: "order_facts",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_facts_amounts",
                schema: "reporting",
                table: "order_facts",
                sql: "total_amount >= 0 AND paid_amount >= 0 AND refunded_amount >= 0 AND discount_amount >= 0 AND cancelled_amount >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_facts_amounts",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.DropColumn(
                name: "cancel_reason",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.DropColumn(
                name: "cancelled_amount",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.DropColumn(
                name: "discount_amount",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.DropColumn(
                name: "items",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.DropColumn(
                name: "promotion_code",
                schema: "reporting",
                table: "order_facts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_facts_amounts",
                schema: "reporting",
                table: "order_facts",
                sql: "total_amount >= 0 AND paid_amount >= 0 AND refunded_amount >= 0");
        }
    }
}
