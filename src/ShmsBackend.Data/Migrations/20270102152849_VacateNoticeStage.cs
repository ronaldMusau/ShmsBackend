using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShmsBackend.Data.Migrations
{
    /// <inheritdoc />
    public partial class VacateNoticeStage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ChangeApprovalStepOrder",
                table: "VacateRequests",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DepositMonthsCovered",
                table: "VacateRequests",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "ForfeitAcceptedAmount",
                table: "VacateRequests",
                type: "decimal(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ForfeitAcceptedAt",
                table: "VacateRequests",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NoticeApprovedAt",
                table: "VacateRequests",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProposedChangeAt",
                table: "VacateRequests",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ProposedChangeById",
                table: "VacateRequests",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProposedChangeByRole",
                table: "VacateRequests",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProposedChangeReason",
                table: "VacateRequests",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ProposedForfeitAcceptedAmount",
                table: "VacateRequests",
                type: "decimal(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProposedVacateMonth",
                table: "VacateRequests",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProposedVacateYear",
                table: "VacateRequests",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Stage",
                table: "VacateApprovalActions",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Inspection");

            // Notices made before the rebuild went straight to the inspection, so they count as approved notices
            // from when they were given, and a sitting one covered just its moving-out month (2 Jan 2027).
            migrationBuilder.Sql("UPDATE VacateRequests SET NoticeApprovedAt = CreatedAt WHERE NoticeApprovedAt IS NULL AND Status NOT IN ('Cancelled', 'Closed')");
            migrationBuilder.Sql("UPDATE VacateRequests SET DepositMonthsCovered = 1 WHERE SitDeposit = 1 AND DepositMonthsCovered = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChangeApprovalStepOrder",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "DepositMonthsCovered",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ForfeitAcceptedAmount",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ForfeitAcceptedAt",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "NoticeApprovedAt",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedChangeAt",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedChangeById",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedChangeByRole",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedChangeReason",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedForfeitAcceptedAmount",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedVacateMonth",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "ProposedVacateYear",
                table: "VacateRequests");

            migrationBuilder.DropColumn(
                name: "Stage",
                table: "VacateApprovalActions");
        }
    }
}
