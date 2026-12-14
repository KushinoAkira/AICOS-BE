using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.WorkforceScheduling.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PayrollRedesign : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "advance",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "allowance",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "bonus",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "insurance_deduction",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "paid_days",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "paid_leave_days",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "penalty",
                schema: "workforce",
                table: "payroll_period_lines",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "category",
                schema: "workforce",
                table: "payroll_adjustments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Other");

            migrationBuilder.AddColumn<decimal>(
                name: "full_time_allowance",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(14,0)",
                precision: 14,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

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

            migrationBuilder.AddColumn<int>(
                name: "standard_working_days",
                schema: "workforce",
                table: "pay_rules",
                type: "integer",
                nullable: false,
                defaultValue: 26);

            migrationBuilder.AddColumn<decimal>(
                name: "sunday_overtime_multiplier",
                schema: "workforce",
                table: "pay_rules",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 2.0m);

            migrationBuilder.AddColumn<decimal>(
                name: "base_salary",
                schema: "workforce",
                table: "employees",
                type: "numeric(14,2)",
                precision: 14,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "hourly_rate",
                schema: "workforce",
                table: "employees",
                type: "numeric(14,2)",
                precision: 14,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "paid_leave_days",
                schema: "workforce",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    employee_id = table.Column<Guid>(type: "uuid", nullable: false),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_paid_leave_days", x => x.id);
                    table.ForeignKey(
                        name: "fk_paid_leave_days_employees_employee_id",
                        column: x => x.employee_id,
                        principalSchema: "workforce",
                        principalTable: "employees",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules",
                sql: "standard_working_days BETWEEN 1 AND 31 AND sunday_overtime_multiplier BETWEEN 1 AND 5 AND insurance_rate BETWEEN 0 AND 0.5 AND full_time_allowance >= 0");

            migrationBuilder.CreateIndex(
                name: "ix_paid_leave_days_employee_id_date",
                schema: "workforce",
                table: "paid_leave_days",
                columns: new[] { "employee_id", "date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_paid_leave_days_tenant_id_branch_id_date",
                schema: "workforce",
                table: "paid_leave_days",
                columns: new[] { "tenant_id", "branch_id", "date" });
            // Lines frozen before the redesign: their old adjustments become a bonus or a penalty, and every worked day was a paid day.
            migrationBuilder.Sql(
                "UPDATE workforce.payroll_period_lines SET paid_days = worked_days, bonus = GREATEST(adjustments, 0), penalty = GREATEST(-adjustments, 0);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "paid_leave_days",
                schema: "workforce");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pay_rules_salary_range",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "advance",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "allowance",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "bonus",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "insurance_deduction",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "paid_days",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "paid_leave_days",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "penalty",
                schema: "workforce",
                table: "payroll_period_lines");

            migrationBuilder.DropColumn(
                name: "category",
                schema: "workforce",
                table: "payroll_adjustments");

            migrationBuilder.DropColumn(
                name: "full_time_allowance",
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
                name: "standard_working_days",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "sunday_overtime_multiplier",
                schema: "workforce",
                table: "pay_rules");

            migrationBuilder.DropColumn(
                name: "base_salary",
                schema: "workforce",
                table: "employees");

            migrationBuilder.DropColumn(
                name: "hourly_rate",
                schema: "workforce",
                table: "employees");
        }
    }
}
