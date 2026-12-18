using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShmsBackend.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPromptUniqueIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ComplaintCheckoutAttempts_CheckoutRequestId",
                table: "ComplaintCheckoutAttempts");

            migrationBuilder.AlterColumn<string>(
                name: "MpesaReceiptNumber",
                table: "VacateCheckoutAttempts",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "CheckoutRequestId",
                table: "VacateCheckoutAttempts",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AlterColumn<string>(
                name: "MpesaReceiptNumber",
                table: "ComplaintCheckoutAttempts",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "UQ_VacateCheckoutAttempts_CheckoutRequestId",
                table: "VacateCheckoutAttempts",
                column: "CheckoutRequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_VacateCheckoutAttempts_MpesaReceiptNumber",
                table: "VacateCheckoutAttempts",
                column: "MpesaReceiptNumber",
                unique: true,
                filter: "[MpesaReceiptNumber] IS NOT NULL AND [MpesaReceiptNumber] <> ''");

            migrationBuilder.CreateIndex(
                name: "UQ_PaymentCheckoutAttempts_CheckoutRequestId",
                table: "PaymentCheckoutAttempts",
                column: "CheckoutRequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplaintCheckoutAttempts_CheckoutRequestId",
                table: "ComplaintCheckoutAttempts",
                column: "CheckoutRequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_ComplaintCheckoutAttempts_MpesaReceiptNumber",
                table: "ComplaintCheckoutAttempts",
                column: "MpesaReceiptNumber",
                unique: true,
                filter: "[MpesaReceiptNumber] IS NOT NULL AND [MpesaReceiptNumber] <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UQ_VacateCheckoutAttempts_CheckoutRequestId",
                table: "VacateCheckoutAttempts");

            migrationBuilder.DropIndex(
                name: "UQ_VacateCheckoutAttempts_MpesaReceiptNumber",
                table: "VacateCheckoutAttempts");

            migrationBuilder.DropIndex(
                name: "UQ_PaymentCheckoutAttempts_CheckoutRequestId",
                table: "PaymentCheckoutAttempts");

            migrationBuilder.DropIndex(
                name: "IX_ComplaintCheckoutAttempts_CheckoutRequestId",
                table: "ComplaintCheckoutAttempts");

            migrationBuilder.DropIndex(
                name: "UQ_ComplaintCheckoutAttempts_MpesaReceiptNumber",
                table: "ComplaintCheckoutAttempts");

            migrationBuilder.AlterColumn<string>(
                name: "MpesaReceiptNumber",
                table: "VacateCheckoutAttempts",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "CheckoutRequestId",
                table: "VacateCheckoutAttempts",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100);

            migrationBuilder.AlterColumn<string>(
                name: "MpesaReceiptNumber",
                table: "ComplaintCheckoutAttempts",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplaintCheckoutAttempts_CheckoutRequestId",
                table: "ComplaintCheckoutAttempts",
                column: "CheckoutRequestId");
        }
    }
}
