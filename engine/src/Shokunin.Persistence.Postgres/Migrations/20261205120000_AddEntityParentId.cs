using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddEntityParentId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ParentId",
                table: "entities",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true,
                collation: "C");

            migrationBuilder.CreateIndex(
                name: "ix_entities_parent_rollup",
                table: "entities",
                columns: new[] { "ParentId", "EntityType", "State", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_entities_parent_rollup",
                table: "entities");

            migrationBuilder.DropColumn(
                name: "ParentId",
                table: "entities");
        }
    }
}
