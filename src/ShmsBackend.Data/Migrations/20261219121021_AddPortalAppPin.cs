using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShmsBackend.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPortalAppPin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AppPinFailedAttempts",
                table: "PortalUsers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "AppPinHash",
                table: "PortalUsers",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AppPinSetAt",
                table: "PortalUsers",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AppPinFailedAttempts",
                table: "PortalUsers");

            migrationBuilder.DropColumn(
                name: "AppPinHash",
                table: "PortalUsers");

            migrationBuilder.DropColumn(
                name: "AppPinSetAt",
                table: "PortalUsers");
        }
    }
}
