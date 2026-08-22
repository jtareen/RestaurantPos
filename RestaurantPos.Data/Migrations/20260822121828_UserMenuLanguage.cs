using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class UserMenuLanguage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_settings_menu_language",
                table: "restaurant_settings");

            migrationBuilder.DropColumn(
                name: "menu_language",
                table: "restaurant_settings");

            migrationBuilder.CreateTable(
                name: "user_preference",
                columns: table => new
                {
                    user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    menu_language = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false, defaultValue: "english"),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_preference", x => x.user_id);
                    table.CheckConstraint("ck_user_preference_menu_language", "menu_language IN ('english', 'urdu')");
                    table.ForeignKey(
                        name: "fk_user_preference_asp_net_users_user_id",
                        column: x => x.user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_preference");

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
    }
}
