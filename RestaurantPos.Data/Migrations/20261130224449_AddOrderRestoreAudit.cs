using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderRestoreAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "restored_at_utc",
                table: "customer_order",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "restored_by_user_id",
                table: "customer_order",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "restored_cancel_reason",
                table: "customer_order",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "restored_cancelled_at_utc",
                table: "customer_order",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "restored_cancelled_by_user_id",
                table: "customer_order",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "restored_at_utc",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "restored_by_user_id",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "restored_cancel_reason",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "restored_cancelled_at_utc",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "restored_cancelled_by_user_id",
                table: "customer_order");
        }
    }
}
