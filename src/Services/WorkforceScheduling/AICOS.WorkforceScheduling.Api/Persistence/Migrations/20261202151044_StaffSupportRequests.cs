using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AICOS.WorkforceScheduling.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StaffSupportRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "staff_support_requests",
                schema: "workforce",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_shift_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_date = table.Column<DateOnly>(type: "date", nullable: false),
                    start_time = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    end_time = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    shift_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    headcount = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_support_requests", x => x.id);
                    table.CheckConstraint("ck_staff_support_requests_headcount", "headcount BETWEEN 1 AND 20");
                    table.ForeignKey(
                        name: "fk_staff_support_requests_work_shifts_work_shift_id",
                        column: x => x.work_shift_id,
                        principalSchema: "workforce",
                        principalTable: "work_shifts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "staff_support_assignments",
                schema: "workforce",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    offering_branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    employee_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shift_assignment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    assigned_by = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_support_assignments", x => x.id);
                    table.ForeignKey(
                        name: "fk_staff_support_assignments_employee_shifts_shift_assignment_",
                        column: x => x.shift_assignment_id,
                        principalSchema: "workforce",
                        principalTable: "employee_shifts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_support_assignments_employees_employee_id",
                        column: x => x.employee_id,
                        principalSchema: "workforce",
                        principalTable: "employees",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_support_assignments_staff_support_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "workforce",
                        principalTable: "staff_support_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_assignments_employee_id",
                schema: "workforce",
                table: "staff_support_assignments",
                column: "employee_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_assignments_offering_branch_id",
                schema: "workforce",
                table: "staff_support_assignments",
                column: "offering_branch_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_assignments_request_id_employee_id",
                schema: "workforce",
                table: "staff_support_assignments",
                columns: new[] { "request_id", "employee_id" },
                unique: true,
                filter: "status = 'Assigned'");

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_assignments_shift_assignment_id",
                schema: "workforce",
                table: "staff_support_assignments",
                column: "shift_assignment_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_requests_branch_id_work_date",
                schema: "workforce",
                table: "staff_support_requests",
                columns: new[] { "branch_id", "work_date" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_requests_tenant_id_branch_id_status",
                schema: "workforce",
                table: "staff_support_requests",
                columns: new[] { "tenant_id", "branch_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_support_requests_work_shift_id",
                schema: "workforce",
                table: "staff_support_requests",
                column: "work_shift_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "staff_support_assignments",
                schema: "workforce");

            migrationBuilder.DropTable(
                name: "staff_support_requests",
                schema: "workforce");
        }
    }
}
