using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.TableReservation.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TableFacilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "table_facilities",
                schema: "table_reservation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    area_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    position_x = table.Column<int>(type: "integer", nullable: false),
                    position_y = table.Column<int>(type: "integer", nullable: false),
                    width = table.Column<int>(type: "integer", nullable: false),
                    height = table.Column<int>(type: "integer", nullable: false),
                    note = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_table_facilities", x => x.id);
                    table.CheckConstraint("ck_table_facilities_position_not_negative", "position_x >= 0 AND position_y >= 0");
                    table.CheckConstraint("ck_table_facilities_size_positive", "width > 0 AND height > 0");
                    table.ForeignKey(
                        name: "fk_table_facilities_table_areas_area_id",
                        column: x => x.area_id,
                        principalSchema: "table_reservation",
                        principalTable: "table_areas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_table_facilities_area_id",
                schema: "table_reservation",
                table: "table_facilities",
                column: "area_id");

            migrationBuilder.CreateIndex(
                name: "ix_table_facilities_branch_id",
                schema: "table_reservation",
                table: "table_facilities",
                column: "branch_id");

            migrationBuilder.CreateIndex(
                name: "ix_table_facilities_tenant_id",
                schema: "table_reservation",
                table: "table_facilities",
                column: "tenant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "table_facilities",
                schema: "table_reservation");
        }
    }
}
