using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddEntityCreatedUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedUtc",
                table: "entities",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            // The default exists only to backfill rows that predate this column, and is dropped
            // immediately so the application must supply a real value on every future insert. Rows
            // backfilled here carry migration time rather than their true creation time: a bounded
            // lie, acceptable ONLY because no deployment of this system exists. That exemption
            // expires the day one does.
            migrationBuilder.Sql(@"ALTER TABLE entities ALTER COLUMN ""CreatedUtc"" DROP DEFAULT;");

            migrationBuilder.CreateIndex(
                name: "ix_entities_created_utc_id",
                table: "entities",
                columns: new[] { "CreatedUtc", "Id" },
                descending: new[] { true, false });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_entities_created_utc_id",
                table: "entities");

            migrationBuilder.DropColumn(
                name: "CreatedUtc",
                table: "entities");
        }
    }
}
