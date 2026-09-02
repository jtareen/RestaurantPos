using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class UnitPresetsBoxCarton : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_unit_preset",
                table: "inventory_item");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_unit_preset",
                table: "inventory_item",
                sql: "unit_preset IN ('kg_g', 'litre_ml', 'dozen_pcs', 'pack_pcs', 'box_pcs', 'carton_bottles', 'kg_only', 'litre_only', 'pcs_only', 'custom')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_unit_preset",
                table: "inventory_item");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_unit_preset",
                table: "inventory_item",
                sql: "unit_preset IN ('kg_g', 'litre_ml', 'dozen_pcs', 'kg_only', 'litre_only', 'pcs_only', 'pack_pcs', 'custom')");
        }
    }
}
