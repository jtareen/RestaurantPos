using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class UrduNameSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_item_deal_header_shape",
                table: "order_item");

            migrationBuilder.AddColumn<string>(
                name: "deal_name_ur_snapshot",
                table: "order_item",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "variant_name_ur_snapshot",
                table: "order_item",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_item_deal_header_shape",
                table: "order_item",
                sql: "(line_type = 'deal_header' AND deal_id IS NOT NULL\r\n    AND deal_name_snapshot IS NOT NULL AND menu_item_id IS NULL)\r\nOR (line_type <> 'deal_header' AND deal_name_snapshot IS NULL\r\n    AND deal_name_ur_snapshot IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_item_deal_header_shape",
                table: "order_item");

            migrationBuilder.DropColumn(
                name: "deal_name_ur_snapshot",
                table: "order_item");

            migrationBuilder.DropColumn(
                name: "variant_name_ur_snapshot",
                table: "order_item");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_item_deal_header_shape",
                table: "order_item",
                sql: "(line_type = 'deal_header' AND deal_id IS NOT NULL\r\n    AND deal_name_snapshot IS NOT NULL AND menu_item_id IS NULL)\r\nOR (line_type <> 'deal_header' AND deal_name_snapshot IS NULL)");
        }
    }
}
