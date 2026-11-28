using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.KitchenOperations.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KitchenLineCancellation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "lines_json",
                schema: "kitchen",
                table: "order_cancellation_receipts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "scope",
                schema: "kitchen",
                table: "order_cancellation_receipts",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ORDER");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "lines_json",
                schema: "kitchen",
                table: "order_cancellation_receipts");

            migrationBuilder.DropColumn(
                name: "scope",
                schema: "kitchen",
                table: "order_cancellation_receipts");
        }
    }
}
