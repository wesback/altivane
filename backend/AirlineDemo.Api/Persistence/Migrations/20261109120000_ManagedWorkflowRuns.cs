using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AirlineDemo.Api.Persistence.Migrations;

[DbContext(typeof(CaseStateDbContext))]
[Migration("20261109120000_ManagedWorkflowRuns")]
public sealed class ManagedWorkflowRuns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        var binaryType = migrationBuilder.ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite"
            ? "BLOB"
            : "binary(32)";
        var jsonType = migrationBuilder.ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite"
            ? "TEXT"
            : "nvarchar(max)";
        migrationBuilder.CreateTable(
            name: "managed_workflow_runs",
            schema: "dbo",
            columns: table => new
            {
                RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserHash = table.Column<byte[]>(type: binaryType, maxLength: 32, nullable: false),
                CaseHash = table.Column<byte[]>(type: binaryType, maxLength: 32, nullable: false),
                Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                StartedAtTicks = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtTicks = table.Column<long>(type: "bigint", nullable: false),
                CompletedAtTicks = table.Column<long>(type: "bigint", nullable: true),
                ErrorCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                RolesJson = table.Column<string>(type: jsonType, nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_managed_workflow_runs", x => x.RunId));
        migrationBuilder.CreateIndex(
            name: "IX_managed_workflow_runs_user_started",
            schema: "dbo",
            table: "managed_workflow_runs",
            columns: ["UserHash", "StartedAtTicks"]);
        migrationBuilder.CreateIndex(
            name: "IX_managed_workflow_runs_user_status",
            schema: "dbo",
            table: "managed_workflow_runs",
            columns: ["UserHash", "Status"]);
        migrationBuilder.Sql(migrationBuilder.ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite"
            ? "INSERT INTO \"managed_workflow_runs\" (\"RunId\", \"UserHash\", \"CaseHash\", \"Status\", \"StartedAtTicks\", \"UpdatedAtTicks\", \"CompletedAtTicks\", \"ErrorCode\", \"RolesJson\") VALUES ('00000000-0000-0000-0000-000000000000', zeroblob(32), zeroblob(32), 'sentinel', 0, 0, NULL, NULL, '[]');"
            : "INSERT INTO dbo.managed_workflow_runs (RunId, UserHash, CaseHash, Status, StartedAtTicks, UpdatedAtTicks, CompletedAtTicks, ErrorCode, RolesJson) VALUES ('00000000-0000-0000-0000-000000000000', CONVERT(binary(32), 0x), CONVERT(binary(32), 0x), N'sentinel', 0, 0, NULL, NULL, N'[]');");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "managed_workflow_runs", schema: "dbo");
}
