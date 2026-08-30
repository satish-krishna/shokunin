using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shokunin.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddEntityPendingEnterMark : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PendingEnterSeq",
                table: "entities",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PendingEnterSince",
                table: "entities",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingEnterSeq",
                table: "entities");

            migrationBuilder.DropColumn(
                name: "PendingEnterSince",
                table: "entities");
        }
    }
}
