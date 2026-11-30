using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.KitchenOperations.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KitchenPickupReleaseGate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "release_at_utc",
                schema: "kitchen",
                table: "kitchen_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_kitchen_tickets_release_at_utc",
                schema: "kitchen",
                table: "kitchen_tickets",
                column: "release_at_utc",
                filter: "release_at_utc IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_kitchen_tickets_release_at_utc",
                schema: "kitchen",
                table: "kitchen_tickets");

            migrationBuilder.DropColumn(
                name: "release_at_utc",
                schema: "kitchen",
                table: "kitchen_tickets");
        }
    }
}
