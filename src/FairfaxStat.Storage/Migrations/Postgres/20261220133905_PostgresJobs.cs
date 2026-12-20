using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace FairfaxStat.Storage.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class PostgresJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "jobs",
                columns: table => new
                {
                    sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    id = table.Column<string>(type: "character varying(36)", nullable: false),
                    operation = table.Column<string>(type: "text", nullable: false),
                    parameters = table.Column<string>(type: "text", nullable: false),
                    versions = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    created_ticks = table.Column<long>(type: "bigint", nullable: false),
                    updated_ticks = table.Column<long>(type: "bigint", nullable: false),
                    finished_ticks = table.Column<long>(type: "bigint", nullable: true),
                    next_attempt_ticks = table.Column<long>(type: "bigint", nullable: true),
                    run_token = table.Column<string>(type: "character varying(36)", nullable: true),
                    deadline_ticks = table.Column<long>(type: "bigint", nullable: true),
                    lease_ticks = table.Column<long>(type: "bigint", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    creation_request_id = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_jobs", x => x.sequence);
                    table.UniqueConstraint("AK_jobs_id", x => x.id);
                    table.CheckConstraint("jobs_attempts", "attempts BETWEEN 0 AND 3");
                    table.CheckConstraint("jobs_state", "state IN ('Queued','Running','RetryWait','Succeeded','Failed')");
                });

            migrationBuilder.CreateTable(
                name: "job_artifacts",
                columns: table => new
                {
                    job_id = table.Column<string>(type: "character varying(36)", nullable: false),
                    snapshot = table.Column<string>(type: "text", nullable: false),
                    report = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_job_artifacts", x => x.job_id);
                    table.ForeignKey(
                        name: "FK_job_artifacts_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "submissions",
                columns: table => new
                {
                    owner_hash = table.Column<string>(type: "text", nullable: false),
                    request_key = table.Column<string>(type: "character varying(36)", nullable: false),
                    job_id = table.Column<string>(type: "character varying(36)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_submissions", x => new { x.owner_hash, x.request_key });
                    table.ForeignKey(
                        name: "FK_submissions_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "jobs_one_worker",
                table: "jobs",
                column: "state",
                unique: true,
                filter: "state = 'Running'");

            migrationBuilder.CreateIndex(
                name: "jobs_queue",
                table: "jobs",
                columns: new[] { "state", "created_ticks" });

            migrationBuilder.CreateIndex(
                name: "IX_submissions_job_id",
                table: "submissions",
                column: "job_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "job_artifacts");

            migrationBuilder.DropTable(
                name: "submissions");

            migrationBuilder.DropTable(
                name: "jobs");
        }
    }
}
