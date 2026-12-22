using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.WorkforceScheduling.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AttendanceBonus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules");

            // Frozen lines keep their old penalty as history (column default 0); no new line writes it, nothing rewrites it.
            migrationBuilder.AddColumn<decimal>(
                name: "attendance_bonus",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "attendance_bonus",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "attendance_bonus_step",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "attendance_late_grace_minutes",
                schema: "workforce",
                table: "pay_rules",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "standard_working_days BETWEEN 1 AND 31 AND full_time_allowance >= 0 AND attendance_bonus >= 0 AND attendance_bonus_step >= 0 AND attendance_late_grace_minutes BETWEEN 0 AND 120");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "attendance_bonus",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "attendance_bonus",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "attendance_bonus_step",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "attendance_late_grace_minutes",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "standard_working_days BETWEEN 1 AND 31 AND full_time_allowance >= 0");
        }
    }
}
