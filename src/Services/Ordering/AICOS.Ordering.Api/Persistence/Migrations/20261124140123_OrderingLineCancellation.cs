using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.Ordering.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderingLineCancellation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "original_quantity",
                schema: "ordering",
                table: "order_items",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "lines_json",
                schema: "ordering",
                table: "order_cancellation_operations",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "scope",
                schema: "ordering",
                table: "order_cancellation_operations",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ORDER");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "original_quantity",
                schema: "ordering",
                table: "order_items");

            migrationBuilder.DropColumn(
                name: "lines_json",
                schema: "ordering",
                table: "order_cancellation_operations");

            migrationBuilder.DropColumn(
                name: "scope",
                schema: "ordering",
                table: "order_cancellation_operations");
        }
    }
}
