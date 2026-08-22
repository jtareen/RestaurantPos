using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class MenuLanguage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "menu_language",
                table: "restaurant_settings",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "english");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_menu_language",
                table: "restaurant_settings",
                sql: "menu_language IN ('english', 'urdu')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_settings_menu_language",
                table: "restaurant_settings");

            migrationBuilder.DropColumn(
                name: "menu_language",
                table: "restaurant_settings");
        }
    }
}
