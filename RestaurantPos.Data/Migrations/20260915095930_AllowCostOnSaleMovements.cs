using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AllowCostOnSaleMovements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_movement_cost_shape",
                table: "stock_movement");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_cost_shape",
                table: "stock_movement",
                sql: "(movement_type IN ('opening', 'purchase', 'purchase_return')\r\n    AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)\r\nOR (movement_type = 'sale'\r\n    AND (total_cost_paisa IS NULL) = (unit_cost_paisa IS NULL))\r\nOR (movement_type NOT IN ('opening', 'purchase', 'purchase_return', 'sale')\r\n    AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_movement_cost_shape",
                table: "stock_movement");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_cost_shape",
                table: "stock_movement",
                sql: "(movement_type IN ('opening', 'purchase', 'purchase_return')\r\n    AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)\r\nOR (movement_type NOT IN ('opening', 'purchase', 'purchase_return')\r\n    AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)");
        }
    }
}
