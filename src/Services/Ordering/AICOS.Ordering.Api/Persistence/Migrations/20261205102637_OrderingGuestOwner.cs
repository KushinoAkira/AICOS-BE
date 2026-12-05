using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.Ordering.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderingGuestOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "guest_owner_id",
                schema: "ordering",
                table: "orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_orders_table_session_id_guest_owner_id",
                schema: "ordering",
                table: "orders",
                columns: new[] { "table_session_id", "guest_owner_id" },
                filter: "guest_owner_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_table_session_id_guest_owner_id",
                schema: "ordering",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "guest_owner_id",
                schema: "ordering",
                table: "orders");
        }
    }
}
