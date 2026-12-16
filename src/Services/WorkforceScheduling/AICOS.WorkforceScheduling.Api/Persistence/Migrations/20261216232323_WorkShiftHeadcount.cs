using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.WorkforceScheduling.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WorkShiftHeadcount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "baristas_needed",
                schema: "workforce",
                table: "work_shifts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "cashiers_needed",
                schema: "workforce",
                table: "work_shifts",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "baristas_needed",
                schema: "workforce",
                table: "work_shifts");

            migrationBuilder.DropColumn(
                name: "cashiers_needed",
                schema: "workforce",
                table: "work_shifts");
        }
    }
}
