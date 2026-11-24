using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.Ordering.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderingSeatingLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "seating_group_id",
                schema: "ordering",
                table: "table_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_table_sessions_tenant_id_seating_group_id",
                schema: "ordering",
                table: "table_sessions",
                columns: new[] { "tenant_id", "seating_group_id" },
                filter: "seating_group_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_table_sessions_tenant_id_seating_group_id",
                schema: "ordering",
                table: "table_sessions");

            migrationBuilder.DropColumn(
                name: "seating_group_id",
                schema: "ordering",
                table: "table_sessions");
        }
    }
}
