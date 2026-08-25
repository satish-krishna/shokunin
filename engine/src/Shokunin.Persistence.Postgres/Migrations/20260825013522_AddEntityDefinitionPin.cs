using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddEntityDefinitionPin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefinitionId",
                table: "entities",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "DefinitionVersion",
                table: "entities",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefinitionId",
                table: "entities");

            migrationBuilder.DropColumn(
                name: "DefinitionVersion",
                table: "entities");
        }
    }
}
