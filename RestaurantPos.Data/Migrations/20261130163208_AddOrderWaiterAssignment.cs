using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderWaiterAssignment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "assign_waiter_to_orders",
                table: "restaurant_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "assigned_waiter_user_id",
                table: "customer_order",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_order_assigned_waiter",
                table: "customer_order",
                column: "assigned_waiter_user_id");

            migrationBuilder.AddForeignKey(
                name: "fk_customer_order_asp_net_users_assigned_waiter_user_id",
                table: "customer_order",
                column: "assigned_waiter_user_id",
                principalTable: "AspNetUsers",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_customer_order_asp_net_users_assigned_waiter_user_id",
                table: "customer_order");

            migrationBuilder.DropIndex(
                name: "ix_order_assigned_waiter",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "assign_waiter_to_orders",
                table: "restaurant_settings");

            migrationBuilder.DropColumn(
                name: "assigned_waiter_user_id",
                table: "customer_order");
        }
    }
}
