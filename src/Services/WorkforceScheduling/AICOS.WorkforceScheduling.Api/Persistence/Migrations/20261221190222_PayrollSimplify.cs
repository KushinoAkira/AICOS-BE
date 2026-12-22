using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.WorkforceScheduling.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PayrollSimplify : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Frozen payroll lines keep their overtime and insurance figures as history; new lines no longer write them.
            migrationBuilder.Sql(
                "ALTER TABLE workforce.payroll_period_lines ALTER COLUMN overtime_hours SET DEFAULT 0, ALTER COLUMN overtime_pay SET DEFAULT 0, ALTER COLUMN insurance_deduction SET DEFAULT 0;");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_overtime_range",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "insurance_enabled",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "insurance_rate",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "overtime_after_hours",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "overtime_multiplier",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "sunday_overtime_multiplier",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "standard_working_days BETWEEN 1 AND 31 AND full_time_allowance >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.AddColumn<bool>(
                name: "insurance_enabled",
                schema: "workforce",
                table: "pay_rules",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<decimal>(
                name: "insurance_rate",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(6,4)",
                precision: 6,
                scale: 4,
                nullable: false,
                defaultValue: 0.105m);

            migrationBuilder.AddColumn<decimal>(
                name: "overtime_after_hours",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "overtime_multiplier",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "sunday_overtime_multiplier",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 2.0m);

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_overtime_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "overtime_after_hours BETWEEN 1 AND 24 AND overtime_multiplier BETWEEN 1 AND 5");

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "standard_working_days BETWEEN 1 AND 31 AND sunday_overtime_multiplier BETWEEN 1 AND 5 AND insurance_rate BETWEEN 0 AND 0.5 AND full_time_allowance >= 0");
        }
    }
}
