using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Modules.Entities.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddClaimedUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClaimedUtc",
                table: "commands",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClaimedUtc",
                table: "commands");
        }
    }
}
