using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServiceMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_area_by_type",
                table: "customer_order");

            migrationBuilder.AddColumn<string>(
                name: "service_mode",
                table: "restaurant_settings",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "tables");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_service_mode",
                table: "restaurant_settings",
                sql: "service_mode IN ('tables', 'counter')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_area_by_type",
                table: "customer_order",
                sql: "(order_type = 'dine_in' AND area_id IS NOT NULL)\r\nOR (area_id IS NULL AND dining_table_id IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_settings_service_mode",
                table: "restaurant_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_order_area_by_type",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "service_mode",
                table: "restaurant_settings");

            migrationBuilder.AddCheckConstraint(
                name: "ck_order_area_by_type",
                table: "customer_order",
                sql: "(order_type = 'dine_in' AND area_id IS NOT NULL)\r\nOR (order_type = 'take_away' AND area_id IS NULL AND dining_table_id IS NULL)");
        }
    }
}
