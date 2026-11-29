using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddKitchenStationsAndCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "code",
                table: "menu_item_variant",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "kitchen_station_id",
                table: "menu_item",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "code",
                table: "deal",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "kitchen_station",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_kitchen_station", x => x.id);
                    table.CheckConstraint("ck_kitchen_station_name", "length(trim(name)) > 0");
                });

            migrationBuilder.CreateIndex(
                name: "ux_variant_code",
                table: "menu_item_variant",
                column: "code",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_variant_code",
                table: "menu_item_variant",
                sql: "code IS NULL OR code ~ '^[A-Z0-9]{1,8}$'");

            migrationBuilder.CreateIndex(
                name: "ix_menu_item_kitchen_station_id",
                table: "menu_item",
                column: "kitchen_station_id");

            migrationBuilder.CreateIndex(
                name: "ux_deal_code",
                table: "deal",
                column: "code",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_deal_code",
                table: "deal",
                sql: "code IS NULL OR code ~ '^[A-Z0-9]{1,8}$'");

            migrationBuilder.CreateIndex(
                name: "ux_kitchen_station_name",
                table: "kitchen_station",
                column: "name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_menu_item_kitchen_station_kitchen_station_id",
                table: "menu_item",
                column: "kitchen_station_id",
                principalTable: "kitchen_station",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_menu_item_kitchen_station_kitchen_station_id",
                table: "menu_item");

            migrationBuilder.DropTable(
                name: "kitchen_station");

            migrationBuilder.DropIndex(
                name: "ux_variant_code",
                table: "menu_item_variant");

            migrationBuilder.DropCheckConstraint(
                name: "ck_variant_code",
                table: "menu_item_variant");

            migrationBuilder.DropIndex(
                name: "ix_menu_item_kitchen_station_id",
                table: "menu_item");

            migrationBuilder.DropIndex(
                name: "ux_deal_code",
                table: "deal");

            migrationBuilder.DropCheckConstraint(
                name: "ck_deal_code",
                table: "deal");

            migrationBuilder.DropColumn(
                name: "code",
                table: "menu_item_variant");

            migrationBuilder.DropColumn(
                name: "kitchen_station_id",
                table: "menu_item");

            migrationBuilder.DropColumn(
                name: "code",
                table: "deal");
        }
    }
}
