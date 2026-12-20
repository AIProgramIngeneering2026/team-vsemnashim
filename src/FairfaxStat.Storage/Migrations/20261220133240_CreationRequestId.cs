using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairfaxStat.Storage.Migrations
{
    /// <inheritdoc />
    public partial class CreationRequestId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "creation_request_id",
                table: "jobs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "creation_request_id",
                table: "jobs");
        }
    }
}
