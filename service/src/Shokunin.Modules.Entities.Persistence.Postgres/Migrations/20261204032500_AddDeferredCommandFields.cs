using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Modules.Entities.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddDeferredCommandFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Actor",
                table: "commands",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayloadJson",
                table: "commands",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_commands_status_entity_id",
                table: "commands",
                columns: new[] { "Status", "EntityId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_commands_status_entity_id",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "Actor",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "PayloadJson",
                table: "commands");
        }
    }
}
