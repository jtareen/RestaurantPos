using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class PartialLineVoid : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_item_voided_shape",
                table: "order_item");

            migrationBuilder.AddColumn<int>(
                name: "voided_quantity",
                table: "order_item",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_item_voided_quantity",
                table: "order_item",
                sql: "voided_quantity >= 0 AND voided_quantity < quantity");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_item_voided_shape",
                table: "order_item",
                sql: "((is_voided OR voided_quantity > 0)\r\n    AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_quantity = 0\r\n    AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_item_voided_quantity",
                table: "order_item");

            migrationBuilder.DropCheckConstraint(
                name: "ck_order_item_voided_shape",
                table: "order_item");

            migrationBuilder.DropColumn(
                name: "voided_quantity",
                table: "order_item");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_item_voided_shape",
                table: "order_item",
                sql: "(is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
        }
    }
}
