using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class ConfigurableOrderStages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_order_status",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "ready_at_utc",
                table: "customer_order");

            migrationBuilder.RenameColumn(
                name: "served_at_utc",
                table: "customer_order",
                newName: "stage_entered_at_utc");

            migrationBuilder.AlterColumn<string>(
                name: "status",
                table: "customer_order",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(10)",
                oldMaxLength: 10);

            migrationBuilder.AddColumn<int>(
                name: "order_stage_id",
                table: "customer_order",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "order_stage",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    hint = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    waiters_may_advance = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_order_stage", x => x.id);
                    table.CheckConstraint("ck_order_stage_name", "length(trim(name)) > 0");
                });

            migrationBuilder.CreateIndex(
                name: "ix_order_stage",
                table: "customer_order",
                column: "order_stage_id",
                filter: "status = 'in_progress'");

            // Seeds the first stage and moves any in-flight order into it, before the new check
            // constraints go on.
            //
            // Both of them reject 'preparing', 'ready' and 'served' — the first because those
            // values are gone from the IN-list, the second because such a row matches none of
            // its three branches. EF has no idea those values were ever in the column, so
            // without this the migration fails on the first AddCheckConstraint and rolls back.
            //
            // All three collapse into one stage. They were mid-service when this ran, the
            // distinction between them is about to stop existing, and preserving it would mean
            // seeding three stages the owner then has to delete.
            migrationBuilder.Sql("""
                INSERT INTO order_stage (name, hint, sort_order, is_active, waiters_may_advance, created_at_utc)
                SELECT 'Punched', 'Sent to the kitchen', 0, true, false, now()
                WHERE NOT EXISTS (SELECT 1 FROM order_stage);

                UPDATE customer_order
                SET status = 'in_progress',
                    order_stage_id = (SELECT id FROM order_stage ORDER BY sort_order, id LIMIT 1),
                    -- Renamed from served_at_utc above, so only orders that reached 'served'
                    -- carry one. The rest fall back to when they were confirmed, which is the
                    -- truthful answer to "how long has this been sitting here".
                    stage_entered_at_utc = COALESCE(stage_entered_at_utc, confirmed_at_utc, created_at_utc)
                WHERE status IN ('preparing', 'ready', 'served');
                """);

            migrationBuilder.AddCheckConstraint(
              name: "ck_order_stage_shape",
              table: "customer_order",
              sql: "(status = 'pending' AND order_stage_id IS NULL)\r\nOR (status = 'in_progress' AND order_stage_id IS NOT NULL\r\n    AND stage_entered_at_utc IS NOT NULL)\r\nOR status IN ('completed', 'cancelled')");

            migrationBuilder.AddCheckConstraint(
              name: "ck_order_status",
              table: "customer_order",
              sql: "status IN ('pending', 'in_progress', 'completed', 'cancelled')");

            migrationBuilder.CreateIndex(
                name: "ix_order_stage_sort",
                table: "order_stage",
                column: "sort_order");

            migrationBuilder.CreateIndex(
                name: "ux_order_stage_name",
                table: "order_stage",
                column: "name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_customer_order_order_stages_order_stage_id",
                table: "customer_order",
                column: "order_stage_id",
                principalTable: "order_stage",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_customer_order_order_stages_order_stage_id",
                table: "customer_order");

            migrationBuilder.DropTable(
                name: "order_stage");

            migrationBuilder.DropIndex(
                name: "ix_order_stage",
                table: "customer_order");

            migrationBuilder.DropCheckConstraint(
                name: "ck_order_stage_shape",
                table: "customer_order");

            migrationBuilder.DropCheckConstraint(
                name: "ck_order_status",
                table: "customer_order");

            migrationBuilder.DropColumn(
                name: "order_stage_id",
                table: "customer_order");

            migrationBuilder.RenameColumn(
                name: "stage_entered_at_utc",
                table: "customer_order",
                newName: "served_at_utc");

            // Has to run before the AlterColumn below narrows status back to 10 characters:
            // 'in_progress' is eleven, so the alter would fail on any row still holding it.
            // Same trap as in Up, in reverse.
            migrationBuilder.Sql("""
                UPDATE customer_order
                SET status = 'preparing'
                WHERE status = 'in_progress';
                """);

            migrationBuilder.AlterColumn<string>(
                name: "status",
                table: "customer_order",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20);

            migrationBuilder.AddColumn<DateTime>(
                name: "ready_at_utc",
                table: "customer_order",
                type: "timestamp with time zone",
                nullable: true);

            // The mirror of the block in Up. 'in_progress' is not in the constraint being
            // restored, so those rows have to move first.
            //
            // Everything lands on 'preparing' because the stage they were in is gone by this
            // point — the table was dropped above. Which is the honest outcome: going back
            // loses the distinction this migration was written to make configurable, and
            // ready_at_utc comes back empty regardless.
            migrationBuilder.AddCheckConstraint(
                name: "ck_order_status",
                table: "customer_order",
                sql: "status IN ('pending', 'preparing', 'ready', 'served', 'completed', 'cancelled')");
        }
    }
}