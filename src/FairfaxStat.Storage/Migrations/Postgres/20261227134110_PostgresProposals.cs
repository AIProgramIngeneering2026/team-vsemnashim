using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairfaxStat.Storage.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class PostgresProposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "proposals",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(36)", nullable: false),
                    job_id = table.Column<string>(type: "character varying(36)", nullable: false),
                    attempt = table.Column<int>(type: "integer", nullable: false),
                    advice = table.Column<string>(type: "text", nullable: false),
                    choice = table.Column<string>(type: "text", nullable: true),
                    decision_comment = table.Column<string>(type: "text", nullable: true),
                    decided_ticks = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_proposals", x => x.id);
                    table.CheckConstraint("proposals_attempt", "attempt BETWEEN 1 AND 3");
                    table.CheckConstraint("proposals_decision", "(choice IS NULL AND decision_comment IS NULL AND decided_ticks IS NULL) OR (choice IS NOT NULL AND choice IN ('accept','reject') AND decided_ticks IS NOT NULL AND decision_comment IS NOT NULL AND length(trim(decision_comment)) > 0 AND length(decision_comment) <= 500)");
                    table.ForeignKey(
                        name: "FK_proposals_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_proposals_job_id_attempt",
                table: "proposals",
                columns: new[] { "job_id", "attempt" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "proposals");
        }
    }
}
