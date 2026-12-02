using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Repository.Migrations
{
    /// <inheritdoc />
    public partial class Addwarningtopipelinejob : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "warning",
                table: "pipeline_jobs",
                type: "text",
                nullable: true);

            // Jobs that completed with no operation have always shown this warning
            migrationBuilder.Sql("""
                UPDATE pipeline_jobs
                SET warning = 'No text resources found'
                WHERE status = 'CompletedNoOperation';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "warning",
                table: "pipeline_jobs");
        }
    }
}
