using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairfaxStat.Storage.Migrations
{
    /// <inheritdoc />
    public partial class InitialJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The original SQLite store had no EF migration history. Stage its rows (or empty
            // tables on a fresh installation) so both paths end up with the same EF schema.
            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS jobs (id, operation, parameters, versions, state, attempts,
                    created_ticks, updated_ticks, finished_ticks, next_attempt_ticks, run_token, deadline_ticks,
                    lease_ticks, error, last_error);
                CREATE TABLE IF NOT EXISTS submissions (owner_hash, request_key, job_id);
                CREATE TABLE IF NOT EXISTS job_artifacts (job_id, snapshot, report);
                ALTER TABLE job_artifacts RENAME TO legacy_artifacts;
                ALTER TABLE submissions RENAME TO legacy_submissions;
                ALTER TABLE jobs RENAME TO legacy_jobs;
                DROP INDEX IF EXISTS jobs_one_worker;
                DROP INDEX IF EXISTS jobs_queue;
                """);

            migrationBuilder.CreateTable(
                name: "jobs",
                columns: table => new
                {
                    sequence = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    operation = table.Column<string>(type: "TEXT", nullable: false),
                    parameters = table.Column<string>(type: "TEXT", nullable: false),
                    versions = table.Column<string>(type: "TEXT", nullable: false),
                    state = table.Column<string>(type: "TEXT", nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    created_ticks = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_ticks = table.Column<long>(type: "INTEGER", nullable: false),
                    finished_ticks = table.Column<long>(type: "INTEGER", nullable: true),
                    next_attempt_ticks = table.Column<long>(type: "INTEGER", nullable: true),
                    run_token = table.Column<string>(type: "TEXT", nullable: true),
                    deadline_ticks = table.Column<long>(type: "INTEGER", nullable: true),
                    lease_ticks = table.Column<long>(type: "INTEGER", nullable: true),
                    error = table.Column<string>(type: "TEXT", nullable: true),
                    last_error = table.Column<string>(type: "TEXT", nullable: true)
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
                    job_id = table.Column<string>(type: "TEXT", nullable: false),
                    snapshot = table.Column<string>(type: "TEXT", nullable: false),
                    report = table.Column<string>(type: "TEXT", nullable: false)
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
                    owner_hash = table.Column<string>(type: "TEXT", nullable: false),
                    request_key = table.Column<string>(type: "TEXT", nullable: false),
                    job_id = table.Column<string>(type: "TEXT", nullable: false)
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

            migrationBuilder.Sql("""
                INSERT INTO jobs (sequence, id, operation, parameters, versions, state, attempts,
                    created_ticks, updated_ticks, finished_ticks, next_attempt_ticks, run_token, deadline_ticks,
                    lease_ticks, error, last_error)
                SELECT rowid, id, operation, parameters, versions, state, attempts, created_ticks, updated_ticks,
                    finished_ticks, next_attempt_ticks, run_token, deadline_ticks, lease_ticks, error, last_error
                FROM legacy_jobs;
                INSERT INTO submissions (owner_hash, request_key, job_id)
                    SELECT owner_hash, request_key, job_id FROM legacy_submissions;
                INSERT INTO job_artifacts (job_id, snapshot, report)
                    SELECT job_id, snapshot, report FROM legacy_artifacts;
                DROP TABLE legacy_artifacts;
                DROP TABLE legacy_submissions;
                DROP TABLE legacy_jobs;
                DROP TABLE IF EXISTS schema_migrations;
                """);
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
