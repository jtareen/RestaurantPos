using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiptPrintMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "receipt_print_mode",
                table: "restaurant_settings",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "always");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_receipt_print_mode",
                table: "restaurant_settings",
                sql: "receipt_print_mode IN ('always', 'ask', 'never')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_settings_receipt_print_mode",
                table: "restaurant_settings");

            migrationBuilder.DropColumn(
                name: "receipt_print_mode",
                table: "restaurant_settings");
        }
    }
}
