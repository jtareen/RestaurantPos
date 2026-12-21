using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTableWaiters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "show_only_table_waiters",
                table: "restaurant_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "dining_table_waiter",
                columns: table => new
                {
                    dining_table_id = table.Column<int>(type: "integer", nullable: false),
                    waiter_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dining_table_waiter", x => new { x.dining_table_id, x.waiter_id });
                    table.ForeignKey(
                        name: "fk_dining_table_waiter_asp_net_users_waiter_id",
                        column: x => x.waiter_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_dining_table_waiter_dining_table_dining_table_id",
                        column: x => x.dining_table_id,
                        principalTable: "dining_table",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dining_table_waiter_waiter",
                table: "dining_table_waiter",
                column: "waiter_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dining_table_waiter");

            migrationBuilder.DropColumn(
                name: "show_only_table_waiters",
                table: "restaurant_settings");
        }
    }
}
