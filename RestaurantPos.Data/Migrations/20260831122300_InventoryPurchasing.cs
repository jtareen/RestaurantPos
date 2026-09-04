using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <summary>
    /// Inventory rev 2 + purchasing.
    ///
    /// Hand-ordered so that existing inventory data survives. The scaffolded version added
    /// storage_location_id and inventory_category_id as NOT NULL DEFAULT 0 and then FK'd them,
    /// which fails on any non-empty table, and dropped `location` and `kitchen_threshold_base`
    /// before anything read them.
    ///
    /// Order here is: create the tables the backfill needs, seed them, add the new columns
    /// nullable, copy the old values across, prove nothing is left behind, then tighten to
    /// NOT NULL and drop the old columns. Safe on an empty database too - every UPDATE is
    /// simply a no-op.
    /// </summary>
    public partial class InventoryPurchasing : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ================================================================
            // 1. Tables the backfill depends on
            // ================================================================

            migrationBuilder.CreateTable(
                name: "storage_location",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    allows_negative = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_sales_point = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_default_receiving = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_storage_location", x => x.id);
                    table.UniqueConstraint("ux_storage_location_id_allows_negative", x => new { x.id, x.allows_negative });
                    table.CheckConstraint("ck_location_sales_point_allows_negative", "NOT is_sales_point OR allows_negative");
                });

            migrationBuilder.CreateTable(
                name: "inventory_category",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_category", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "supplier",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    contact_person = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    address = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    credit_days = table.Column<int>(type: "integer", nullable: true),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_supplier", x => x.id);
                    table.CheckConstraint("ck_supplier_credit_days", "credit_days IS NULL OR credit_days >= 0");
                });

            migrationBuilder.CreateTable(
                name: "document_counter",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    next_number = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_counter", x => x.key);
                    table.CheckConstraint("ck_document_counter_positive", "next_number >= 1");
                });

            migrationBuilder.CreateIndex(
                name: "ux_storage_location_name",
                table: "storage_location",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_storage_location_is_sales_point",
                table: "storage_location",
                column: "is_sales_point",
                unique: true,
                filter: "is_sales_point");

            migrationBuilder.CreateIndex(
                name: "ix_storage_location_is_default_receiving",
                table: "storage_location",
                column: "is_default_receiving",
                unique: true,
                filter: "is_default_receiving");

            migrationBuilder.CreateIndex(
                name: "ux_inventory_category_name",
                table: "inventory_category",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_supplier_name",
                table: "supplier",
                column: "name",
                unique: true);

            // ================================================================
            // 2. Seed the two locations Phase 1 hard-coded, plus a category
            //
            // No explicit ids: the identity sequence must stay in step, and the backfill
            // below looks them up by name anyway. DatabaseSeeder is a no-op afterwards
            // because it checks whether any location exists at all.
            // ================================================================

            migrationBuilder.Sql("""
                INSERT INTO storage_location
                    (name, allows_negative, is_sales_point, is_default_receiving, is_active, sort_order, created_at_utc)
                SELECT 'Store', false, false, true, true, 0, now()
                WHERE NOT EXISTS (SELECT 1 FROM storage_location WHERE name = 'Store');

                INSERT INTO storage_location
                    (name, allows_negative, is_sales_point, is_default_receiving, is_active, sort_order, created_at_utc)
                SELECT 'Kitchen', true, true, false, true, 1, now()
                WHERE NOT EXISTS (SELECT 1 FROM storage_location WHERE name = 'Kitchen');

                INSERT INTO inventory_category (name, is_active, sort_order, created_at_utc)
                SELECT 'Uncategorised', true, 0, now()
                WHERE NOT EXISTS (SELECT 1 FROM inventory_category);

                INSERT INTO document_counter (key, next_number) VALUES
                    ('purchase', 1), ('purchase_return', 1), ('supplier_payment', 1)
                ON CONFLICT (key) DO NOTHING;
                """);

            // ================================================================
            // 3. New columns, NULLABLE for now so existing rows survive the add
            // ================================================================

            migrationBuilder.AddColumn<int>(
                name: "storage_location_id",
                table: "inventory_stock",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "allows_negative",
                table: "inventory_stock",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "min_threshold_base",
                table: "inventory_stock",
                type: "numeric(14,3)",
                precision: 14,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "storage_location_id",
                table: "stock_movement",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "from_storage_location_id",
                table: "stock_transfer",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "to_storage_location_id",
                table: "stock_transfer",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "inventory_category_id",
                table: "inventory_item",
                type: "integer",
                nullable: true);

            // These four are genuinely nullable or have a real default, so they add safely.

            migrationBuilder.AddColumn<int>(
                name: "purchase_line_id",
                table: "stock_movement",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "purchase_return_line_id",
                table: "stock_movement",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reason",
                table: "stock_movement",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "reverses_movement_id",
                table: "stock_movement",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "stock_batch_id",
                table: "stock_movement",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "expiry_warning_days",
                table: "inventory_item",
                type: "integer",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddColumn<bool>(
                name: "tracks_expiry",
                table: "inventory_item",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "preferred_supplier_id",
                table: "inventory_item",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "purchase_tax_enabled",
                table: "restaurant_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "purchase_tax_mode",
                table: "restaurant_settings",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "purchase_tax_rate",
                table: "restaurant_settings",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: true);

            // ================================================================
            // 4. Backfill. Every statement is a no-op on an empty database.
            // ================================================================

            migrationBuilder.Sql("""
                -- store -> Store, kitchen -> Kitchen. allows_negative comes from the parent
                -- location, which is exactly what the composite FK will enforce afterwards.
                UPDATE inventory_stock s
                SET storage_location_id = l.id,
                    allows_negative     = l.allows_negative
                FROM storage_location l
                WHERE (s.location = 'store'   AND l.name = 'Store')
                   OR (s.location = 'kitchen' AND l.name = 'Kitchen');

                -- kitchen_threshold_base was a per-item column meaning "low at the kitchen".
                -- It becomes a per-location threshold on the sales point's stock row.
                UPDATE inventory_stock s
                SET min_threshold_base = i.kitchen_threshold_base
                FROM inventory_item i, storage_location l
                WHERE i.id = s.inventory_item_id
                  AND l.id = s.storage_location_id
                  AND l.is_sales_point
                  AND i.kitchen_threshold_base IS NOT NULL;

                UPDATE stock_movement m
                SET storage_location_id = l.id
                FROM storage_location l
                WHERE (m.location = 'store'   AND l.name = 'Store')
                   OR (m.location = 'kitchen' AND l.name = 'Kitchen');

                UPDATE stock_transfer t
                SET from_storage_location_id = l.id
                FROM storage_location l
                WHERE (t.from_location = 'store'   AND l.name = 'Store')
                   OR (t.from_location = 'kitchen' AND l.name = 'Kitchen');

                UPDATE stock_transfer t
                SET to_storage_location_id = l.id
                FROM storage_location l
                WHERE (t.to_location = 'store'   AND l.name = 'Store')
                   OR (t.to_location = 'kitchen' AND l.name = 'Kitchen');

                UPDATE inventory_item
                SET inventory_category_id = (SELECT id FROM inventory_category ORDER BY id LIMIT 1)
                WHERE inventory_category_id IS NULL;

                -- Legacy 'purchase' movements predate purchase documents, so they can never
                -- satisfy ck_movement_purchase_link. They are reclassified as 'opening',
                -- which is what they actually are: stock that entered before the system had
                -- bills. Lossless - opening requires a positive quantity and a cost, and the
                -- old constraints already guaranteed both for purchases.
                UPDATE stock_movement
                SET movement_type = 'opening'
                WHERE movement_type = 'purchase' AND purchase_line_id IS NULL;
                """);

            // ================================================================
            // 5. Prove the backfill left nothing behind before tightening
            // ================================================================

            migrationBuilder.Sql("""
                DO $$
                DECLARE orphans int;
                BEGIN
                    SELECT
                        (SELECT count(*) FROM inventory_stock WHERE storage_location_id IS NULL OR allows_negative IS NULL)
                      + (SELECT count(*) FROM stock_movement  WHERE storage_location_id IS NULL)
                      + (SELECT count(*) FROM stock_transfer  WHERE from_storage_location_id IS NULL OR to_storage_location_id IS NULL)
                      + (SELECT count(*) FROM inventory_item  WHERE inventory_category_id IS NULL)
                    INTO orphans;

                    IF orphans > 0 THEN
                        RAISE EXCEPTION
                            'InventoryPurchasing: % row(s) could not be mapped to a storage location or category. Migration aborted, nothing lost.', orphans;
                    END IF;
                END $$;
                """);

            // ================================================================
            // 6. Drop the old shape. Constraints first - several of them name
            //    columns that are about to disappear.
            // ================================================================

            migrationBuilder.DropCheckConstraint(name: "ck_transfer_distinct_locations", table: "stock_transfer");
            migrationBuilder.DropCheckConstraint(name: "ck_transfer_locations", table: "stock_transfer");

            migrationBuilder.DropCheckConstraint(name: "ck_movement_cost_shape", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_location", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_sale_link", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_sign", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_type", table: "stock_movement");

            migrationBuilder.DropCheckConstraint(name: "ck_stock_location", table: "inventory_stock");
            migrationBuilder.DropCheckConstraint(name: "ck_stock_store_non_negative", table: "inventory_stock");
            migrationBuilder.DropPrimaryKey(name: "pk_inventory_stock", table: "inventory_stock");

            migrationBuilder.DropCheckConstraint(name: "ck_inventory_thresholds_non_negative", table: "inventory_item");

            migrationBuilder.DropColumn(name: "from_location", table: "stock_transfer");
            migrationBuilder.DropColumn(name: "to_location", table: "stock_transfer");
            migrationBuilder.DropColumn(name: "location", table: "stock_movement");
            migrationBuilder.DropColumn(name: "location", table: "inventory_stock");
            migrationBuilder.DropColumn(name: "kitchen_threshold_base", table: "inventory_item");

            // ================================================================
            // 7. Tighten the backfilled columns to NOT NULL
            //
            // No defaultValue: the model has none, and a stray database default would show
            // up as drift in the next migration.
            // ================================================================

            migrationBuilder.AlterColumn<int>(
                name: "storage_location_id",
                table: "inventory_stock",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AlterColumn<bool>(
                name: "allows_negative",
                table: "inventory_stock",
                type: "boolean",
                nullable: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "storage_location_id",
                table: "stock_movement",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "from_storage_location_id",
                table: "stock_transfer",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "to_storage_location_id",
                table: "stock_transfer",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "inventory_category_id",
                table: "inventory_item",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AddPrimaryKey(
                name: "pk_inventory_stock",
                table: "inventory_stock",
                columns: new[] { "inventory_item_id", "storage_location_id" });

            // ================================================================
            // 8. The remaining new tables
            // ================================================================

            migrationBuilder.CreateTable(
                name: "purchase",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    purchase_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    supplier_id = table.Column<int>(type: "integer", nullable: false),
                    purchase_date = table.Column<DateOnly>(type: "date", nullable: false),
                    due_date = table.Column<DateOnly>(type: "date", nullable: true),
                    supplier_invoice_no = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    storage_location_id = table.Column<int>(type: "integer", nullable: false),
                    subtotal_paisa = table.Column<int>(type: "integer", nullable: false),
                    discount_paisa = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    tax_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false, defaultValue: "none"),
                    tax_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    tax_mode = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    tax_paisa = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    other_charges_paisa = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    total_paisa = table.Column<int>(type: "integer", nullable: false),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    voided_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    void_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase", x => x.id);
                    table.CheckConstraint("ck_purchase_amounts_non_negative", "subtotal_paisa >= 0 AND discount_paisa >= 0 AND tax_paisa >= 0\r\nAND other_charges_paisa >= 0 AND total_paisa >= 0");
                    table.CheckConstraint("ck_purchase_discount_cap", "discount_paisa <= subtotal_paisa");
                    table.CheckConstraint("ck_purchase_due_date", "due_date IS NULL OR due_date >= purchase_date");
                    table.CheckConstraint("ck_purchase_tax_mode", "tax_mode IS NULL OR tax_mode IN ('exclusive', 'inclusive')");
                    table.CheckConstraint("ck_purchase_tax_rate_range", "tax_rate IS NULL OR (tax_rate >= 0 AND tax_rate <= 100)");
                    table.CheckConstraint("ck_purchase_tax_shape", "(tax_type = 'none' AND tax_mode IS NULL AND tax_rate IS NULL AND tax_paisa = 0)\r\nOR (tax_type = 'percent' AND tax_mode IS NOT NULL AND tax_rate IS NOT NULL)\r\nOR (tax_type = 'amount' AND tax_mode IS NOT NULL AND tax_rate IS NULL)");
                    table.CheckConstraint("ck_purchase_tax_type", "tax_type IN ('none', 'percent', 'amount')");
                    table.CheckConstraint("ck_purchase_total", "(tax_mode = 'inclusive'\r\n    AND total_paisa = subtotal_paisa - discount_paisa + other_charges_paisa)\r\nOR (tax_mode IS DISTINCT FROM 'inclusive'\r\n    AND total_paisa = subtotal_paisa - discount_paisa + tax_paisa + other_charges_paisa)");
                    table.CheckConstraint("ck_purchase_voided_shape", "(is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_purchase_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_asp_net_users_voided_by_user_id",
                        column: x => x.voided_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_storage_locations_storage_location_id",
                        column: x => x.storage_location_id,
                        principalTable: "storage_location",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_suppliers_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "supplier",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "supplier_payment",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    payment_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    supplier_id = table.Column<int>(type: "integer", nullable: false),
                    payment_date = table.Column<DateOnly>(type: "date", nullable: false),
                    direction = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    amount_paisa = table.Column<int>(type: "integer", nullable: false),
                    method = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reference = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    voided_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    void_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_supplier_payment", x => x.id);
                    table.CheckConstraint("ck_payment_amount_positive", "amount_paisa > 0");
                    table.CheckConstraint("ck_payment_direction", "direction IN ('paid', 'received')");
                    table.CheckConstraint("ck_payment_method", "method IN ('cash', 'bank_transfer', 'cheque', 'card', 'other')");
                    table.CheckConstraint("ck_payment_voided_shape", "(is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_supplier_payment_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_payment_asp_net_users_voided_by_user_id",
                        column: x => x.voided_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_payment_supplier_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "supplier",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "purchase_line",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    purchase_id = table.Column<int>(type: "integer", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    item_name_snapshot = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    quantity_entered = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    entered_unit_snapshot = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    units_per_purchase_snapshot = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    line_total_paisa = table.Column<int>(type: "integer", nullable: false),
                    unit_cost_per_base_paisa = table.Column<decimal>(type: "numeric(14,4)", precision: 14, scale: 4, nullable: false),
                    expiry_date = table.Column<DateOnly>(type: "date", nullable: true),
                    batch_code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    notes = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_line", x => x.id);
                    table.CheckConstraint("ck_purchase_line_quantity_positive", "quantity_base > 0");
                    table.CheckConstraint("ck_purchase_line_total_non_negative", "line_total_paisa >= 0");
                    table.CheckConstraint("ck_purchase_line_unit_cost_non_negative", "unit_cost_per_base_paisa >= 0");
                    table.ForeignKey(
                        name: "fk_purchase_line_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_line_purchase_purchase_id",
                        column: x => x.purchase_id,
                        principalTable: "purchase",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "purchase_return",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    return_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    purchase_id = table.Column<int>(type: "integer", nullable: false),
                    return_date = table.Column<DateOnly>(type: "date", nullable: false),
                    total_paisa = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    voided_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    void_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_return", x => x.id);
                    table.CheckConstraint("ck_return_total_non_negative", "total_paisa >= 0");
                    table.CheckConstraint("ck_return_voided_shape", "(is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_purchase_return_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_return_asp_net_users_voided_by_user_id",
                        column: x => x.voided_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_return_purchase_purchase_id",
                        column: x => x.purchase_id,
                        principalTable: "purchase",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_allocation",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_payment_id = table.Column<int>(type: "integer", nullable: false),
                    purchase_id = table.Column<int>(type: "integer", nullable: false),
                    amount_paisa = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_allocation", x => x.id);
                    table.CheckConstraint("ck_allocation_amount_positive", "amount_paisa > 0");
                    table.ForeignKey(
                        name: "fk_payment_allocation_purchases_purchase_id",
                        column: x => x.purchase_id,
                        principalTable: "purchase",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_allocation_supplier_payments_supplier_payment_id",
                        column: x => x.supplier_payment_id,
                        principalTable: "supplier_payment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "stock_batch",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    purchase_line_id = table.Column<int>(type: "integer", nullable: true),
                    batch_code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    expiry_date = table.Column<DateOnly>(type: "date", nullable: true),
                    received_on = table.Column<DateOnly>(type: "date", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stock_batch", x => x.id);
                    table.ForeignKey(
                        name: "fk_stock_batch_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_stock_batch_purchase_line_purchase_line_id",
                        column: x => x.purchase_line_id,
                        principalTable: "purchase_line",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "purchase_return_line",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    purchase_return_id = table.Column<int>(type: "integer", nullable: false),
                    purchase_line_id = table.Column<int>(type: "integer", nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    line_total_paisa = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_return_line", x => x.id);
                    table.CheckConstraint("ck_return_line_quantity_positive", "quantity_base > 0");
                    table.CheckConstraint("ck_return_line_total_non_negative", "line_total_paisa >= 0");
                    table.ForeignKey(
                        name: "fk_purchase_return_line_purchase_line_purchase_line_id",
                        column: x => x.purchase_line_id,
                        principalTable: "purchase_line",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_return_line_purchase_return_purchase_return_id",
                        column: x => x.purchase_return_id,
                        principalTable: "purchase_return",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "supplier_ledger_entry",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_id = table.Column<int>(type: "integer", nullable: false),
                    entry_date = table.Column<DateOnly>(type: "date", nullable: false),
                    entry_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    amount_paisa = table.Column<int>(type: "integer", nullable: false),
                    purchase_id = table.Column<int>(type: "integer", nullable: true),
                    purchase_return_id = table.Column<int>(type: "integer", nullable: true),
                    supplier_payment_id = table.Column<int>(type: "integer", nullable: true),
                    reverses_entry_id = table.Column<int>(type: "integer", nullable: true),
                    notes = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_supplier_ledger_entry", x => x.id);
                    table.CheckConstraint("ck_ledger_amount_nonzero", "amount_paisa <> 0");
                    table.CheckConstraint("ck_ledger_document_shape", "(entry_type = 'purchase' AND purchase_id IS NOT NULL\r\n    AND purchase_return_id IS NULL AND supplier_payment_id IS NULL)\r\nOR (entry_type = 'purchase_return' AND purchase_return_id IS NOT NULL\r\n    AND purchase_id IS NULL AND supplier_payment_id IS NULL)\r\nOR (entry_type = 'payment' AND supplier_payment_id IS NOT NULL\r\n    AND purchase_id IS NULL AND purchase_return_id IS NULL)\r\nOR (entry_type IN ('opening', 'adjustment') AND purchase_id IS NULL\r\n    AND purchase_return_id IS NULL AND supplier_payment_id IS NULL)");
                    table.CheckConstraint("ck_ledger_sign", "reverses_entry_id IS NOT NULL\r\nOR (entry_type = 'purchase' AND amount_paisa > 0)\r\nOR (entry_type = 'purchase_return' AND amount_paisa < 0)\r\nOR entry_type IN ('opening', 'payment', 'adjustment')");
                    table.CheckConstraint("ck_ledger_type", "entry_type IN ('opening', 'purchase', 'purchase_return', 'payment', 'adjustment')");
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_purchase_purchase_id",
                        column: x => x.purchase_id,
                        principalTable: "purchase",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_purchase_return_purchase_return_id",
                        column: x => x.purchase_return_id,
                        principalTable: "purchase_return",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_supplier_ledger_entry_reverses_entry_",
                        column: x => x.reverses_entry_id,
                        principalTable: "supplier_ledger_entry",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_supplier_payments_supplier_payment_id",
                        column: x => x.supplier_payment_id,
                        principalTable: "supplier_payment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_supplier_ledger_entry_supplier_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "supplier",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // ================================================================
            // 9. Indexes and check constraints on the altered tables
            // ================================================================

            migrationBuilder.CreateIndex(
                name: "ix_stock_transfer_from_storage_location_id",
                table: "stock_transfer",
                column: "from_storage_location_id");

            migrationBuilder.CreateIndex(
                name: "ix_stock_transfer_to_storage_location_id",
                table: "stock_transfer",
                column: "to_storage_location_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_transfer_distinct_locations",
                table: "stock_transfer",
                sql: "from_storage_location_id <> to_storage_location_id");

            migrationBuilder.CreateIndex(
                name: "ix_movement_batch_location",
                table: "stock_movement",
                columns: new[] { "stock_batch_id", "storage_location_id" });

            migrationBuilder.CreateIndex(
                name: "ix_movement_location_time",
                table: "stock_movement",
                columns: new[] { "storage_location_id", "created_at_utc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_movement_purchase_line",
                table: "stock_movement",
                column: "purchase_line_id");

            migrationBuilder.CreateIndex(
                name: "ix_stock_movement_purchase_return_line_id",
                table: "stock_movement",
                column: "purchase_return_line_id");

            migrationBuilder.CreateIndex(
                name: "ux_movement_reverses",
                table: "stock_movement",
                column: "reverses_movement_id",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_cost_shape",
                table: "stock_movement",
                sql: "(movement_type IN ('opening', 'purchase', 'purchase_return')\r\n    AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)\r\nOR (movement_type NOT IN ('opening', 'purchase', 'purchase_return')\r\n    AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_purchase_link",
                table: "stock_movement",
                sql: "(movement_type = 'purchase' AND purchase_line_id IS NOT NULL)\r\nOR (movement_type <> 'purchase' AND purchase_line_id IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_reason",
                table: "stock_movement",
                sql: "reason IS NULL OR reason IN ('count_correction', 'expired', 'spoiled', 'damaged', 'spillage', 'staff_meal', 'other')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_reason_shape",
                table: "stock_movement",
                sql: "(movement_type = 'wastage' AND reason IS NOT NULL)\r\nOR movement_type = 'adjustment'\r\nOR (movement_type NOT IN ('wastage', 'adjustment') AND reason IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_return_link",
                table: "stock_movement",
                sql: "(movement_type = 'purchase_return' AND purchase_return_line_id IS NOT NULL)\r\nOR (movement_type <> 'purchase_return' AND purchase_return_line_id IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_sale_link",
                table: "stock_movement",
                sql: "(movement_type = 'sale' AND order_item_id IS NOT NULL)\r\nOR (movement_type <> 'sale' AND order_item_id IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_sign",
                table: "stock_movement",
                sql: "reverses_movement_id IS NOT NULL\r\nOR (movement_type IN ('opening', 'purchase', 'transfer_in') AND quantity_base > 0)\r\nOR (movement_type IN ('purchase_return', 'transfer_out', 'sale', 'wastage') AND quantity_base < 0)\r\nOR movement_type = 'adjustment'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_type",
                table: "stock_movement",
                sql: "movement_type IN ('opening', 'purchase', 'purchase_return', 'transfer_in', 'transfer_out', 'sale', 'wastage', 'adjustment')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_purchase_tax_mode",
                table: "restaurant_settings",
                sql: "purchase_tax_mode IS NULL OR purchase_tax_mode IN ('exclusive', 'inclusive')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_purchase_tax_rate_range",
                table: "restaurant_settings",
                sql: "purchase_tax_rate IS NULL OR (purchase_tax_rate >= 0 AND purchase_tax_rate <= 100)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_settings_purchase_tax_shape",
                table: "restaurant_settings",
                sql: "(purchase_tax_enabled AND purchase_tax_rate IS NOT NULL AND purchase_tax_mode IS NOT NULL)\r\nOR (NOT purchase_tax_enabled AND purchase_tax_rate IS NULL AND purchase_tax_mode IS NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_stock_storage_location_id_allows_negative",
                table: "inventory_stock",
                columns: new[] { "storage_location_id", "allows_negative" });

            migrationBuilder.CreateIndex(
                name: "ix_stock_location",
                table: "inventory_stock",
                column: "storage_location_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_non_negative",
                table: "inventory_stock",
                sql: "allows_negative OR quantity_base >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_threshold_non_negative",
                table: "inventory_stock",
                sql: "min_threshold_base IS NULL OR min_threshold_base >= 0");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_item_category",
                table: "inventory_item",
                column: "inventory_category_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_item_id",
                table: "inventory_item",
                column: "id",
                filter: "tracks_expiry");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_item_preferred_supplier_id",
                table: "inventory_item",
                column: "preferred_supplier_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_expiry_warning_days",
                table: "inventory_item",
                sql: "expiry_warning_days >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_thresholds_non_negative",
                table: "inventory_item",
                sql: "reorder_threshold_base IS NULL OR reorder_threshold_base >= 0");

            // Indexes on the new tables

            migrationBuilder.CreateIndex(
                name: "ix_allocation_purchase",
                table: "payment_allocation",
                column: "purchase_id");

            migrationBuilder.CreateIndex(
                name: "ux_allocation_payment_purchase",
                table: "payment_allocation",
                columns: new[] { "supplier_payment_id", "purchase_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_created_by_user_id",
                table: "purchase",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_due_date",
                table: "purchase",
                column: "due_date",
                filter: "NOT is_voided");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_purchase_date",
                table: "purchase",
                column: "purchase_date",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_storage_location_id",
                table: "purchase",
                column: "storage_location_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_supplier_date",
                table: "purchase",
                columns: new[] { "supplier_id", "purchase_date" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_purchase_voided_by_user_id",
                table: "purchase",
                column: "voided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_purchase_no",
                table: "purchase",
                column: "purchase_no",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_line_item",
                table: "purchase_line",
                column: "inventory_item_id");

            migrationBuilder.CreateIndex(
                name: "ux_purchase_line_no",
                table: "purchase_line",
                columns: new[] { "purchase_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_return_created_by_user_id",
                table: "purchase_return",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_return_purchase",
                table: "purchase_return",
                column: "purchase_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_return_return_date",
                table: "purchase_return",
                column: "return_date",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_return_voided_by_user_id",
                table: "purchase_return",
                column: "voided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_purchase_return_no",
                table: "purchase_return",
                column: "return_no",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_return_line_purchase_line",
                table: "purchase_return_line",
                column: "purchase_line_id");

            migrationBuilder.CreateIndex(
                name: "ux_return_line_purchase_line",
                table: "purchase_return_line",
                columns: new[] { "purchase_return_id", "purchase_line_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_stock_batch_item_expiry",
                table: "stock_batch",
                columns: new[] { "inventory_item_id", "expiry_date" });

            migrationBuilder.CreateIndex(
                name: "ix_stock_batch_purchase_line",
                table: "stock_batch",
                column: "purchase_line_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_supplier_date",
                table: "supplier_ledger_entry",
                columns: new[] { "supplier_id", "entry_date", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_supplier_ledger_entry_created_by_user_id",
                table: "supplier_ledger_entry",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_ledger_entry_purchase_id",
                table: "supplier_ledger_entry",
                column: "purchase_id");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_ledger_entry_purchase_return_id",
                table: "supplier_ledger_entry",
                column: "purchase_return_id");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_ledger_entry_supplier_id",
                table: "supplier_ledger_entry",
                column: "supplier_id",
                unique: true,
                filter: "entry_type = 'opening'");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_ledger_entry_supplier_payment_id",
                table: "supplier_ledger_entry",
                column: "supplier_payment_id");

            migrationBuilder.CreateIndex(
                name: "ux_ledger_reverses",
                table: "supplier_ledger_entry",
                column: "reverses_entry_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_payment_supplier_date",
                table: "supplier_payment",
                columns: new[] { "supplier_id", "payment_date" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_supplier_payment_created_by_user_id",
                table: "supplier_payment",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_payment_payment_date",
                table: "supplier_payment",
                column: "payment_date",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_supplier_payment_voided_by_user_id",
                table: "supplier_payment",
                column: "voided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_payment_no",
                table: "supplier_payment",
                column: "payment_no",
                unique: true);

            // ================================================================
            // 10. Foreign keys from the altered tables
            // ================================================================

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_item_inventory_category_inventory_category_id",
                table: "inventory_item",
                column: "inventory_category_id",
                principalTable: "inventory_category",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_item_suppliers_preferred_supplier_id",
                table: "inventory_item",
                column: "preferred_supplier_id",
                principalTable: "supplier",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_stock_storage_location",
                table: "inventory_stock",
                columns: new[] { "storage_location_id", "allows_negative" },
                principalTable: "storage_location",
                principalColumns: new[] { "id", "allows_negative" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_movement_purchase_line_purchase_line_id",
                table: "stock_movement",
                column: "purchase_line_id",
                principalTable: "purchase_line",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_movement_purchase_return_line_purchase_return_line_id",
                table: "stock_movement",
                column: "purchase_return_line_id",
                principalTable: "purchase_return_line",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_movement_stock_batch_stock_batch_id",
                table: "stock_movement",
                column: "stock_batch_id",
                principalTable: "stock_batch",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_movement_stock_movement_reverses_movement_id",
                table: "stock_movement",
                column: "reverses_movement_id",
                principalTable: "stock_movement",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_movement_storage_locations_storage_location_id",
                table: "stock_movement",
                column: "storage_location_id",
                principalTable: "storage_location",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_transfer_storage_locations_from_storage_location_id",
                table: "stock_transfer",
                column: "from_storage_location_id",
                principalTable: "storage_location",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_stock_transfer_storage_locations_to_storage_location_id",
                table: "stock_transfer",
                column: "to_storage_location_id",
                principalTable: "storage_location",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // ================================================================
            // 11. ON UPDATE CASCADE on the composite FK
            //
            // EF Core models ON DELETE but not ON UPDATE, so this is hand-written.
            // Without it, allows_negative can never be changed on a location that holds
            // stock rows, which means a room's kind is frozen for life.
            //
            // With it, one UPDATE on storage_location propagates to every stock row and
            // ck_stock_non_negative re-evaluates on each - so turning a service point back
            // into a store room while it holds a negative balance aborts by itself.
            // The service layer must NOT duplicate that check.
            //
            // Invisible to the model snapshot, so it survives future migrations untouched.
            // ================================================================

            migrationBuilder.Sql("""
                ALTER TABLE inventory_stock
                    DROP CONSTRAINT fk_inventory_stock_storage_location;

                ALTER TABLE inventory_stock
                    ADD CONSTRAINT fk_inventory_stock_storage_location
                    FOREIGN KEY (storage_location_id, allows_negative)
                    REFERENCES storage_location (id, allows_negative)
                    ON UPDATE CASCADE ON DELETE RESTRICT;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Refuse rather than corrupt. Phase 1 has no vocabulary for a third location,
            // for wastage, for purchase returns or for reversals, so rolling back after any
            // of those exist would silently discard real records.
            migrationBuilder.Sql("""
                DO $$
                DECLARE blockers int;
                BEGIN
                    SELECT
                        (SELECT count(*) FROM storage_location WHERE name NOT IN ('Store', 'Kitchen'))
                      + (SELECT count(*) FROM stock_movement WHERE movement_type IN ('wastage', 'purchase_return')
                                                                OR reverses_movement_id IS NOT NULL)
                      + (SELECT count(*) FROM purchase)
                      + (SELECT count(*) FROM stock_batch)
                    INTO blockers;

                    IF blockers > 0 THEN
                        RAISE EXCEPTION
                            'InventoryPurchasing rollback refused: % row(s) exist that Phase 1 cannot represent. Back up and clear them first.', blockers;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropForeignKey(name: "fk_inventory_item_inventory_category_inventory_category_id", table: "inventory_item");
            migrationBuilder.DropForeignKey(name: "fk_inventory_item_suppliers_preferred_supplier_id", table: "inventory_item");
            migrationBuilder.DropForeignKey(name: "fk_inventory_stock_storage_location", table: "inventory_stock");
            migrationBuilder.DropForeignKey(name: "fk_stock_movement_purchase_line_purchase_line_id", table: "stock_movement");
            migrationBuilder.DropForeignKey(name: "fk_stock_movement_purchase_return_line_purchase_return_line_id", table: "stock_movement");
            migrationBuilder.DropForeignKey(name: "fk_stock_movement_stock_batch_stock_batch_id", table: "stock_movement");
            migrationBuilder.DropForeignKey(name: "fk_stock_movement_stock_movement_reverses_movement_id", table: "stock_movement");
            migrationBuilder.DropForeignKey(name: "fk_stock_movement_storage_locations_storage_location_id", table: "stock_movement");
            migrationBuilder.DropForeignKey(name: "fk_stock_transfer_storage_locations_from_storage_location_id", table: "stock_transfer");
            migrationBuilder.DropForeignKey(name: "fk_stock_transfer_storage_locations_to_storage_location_id", table: "stock_transfer");

            migrationBuilder.DropTable(name: "document_counter");
            migrationBuilder.DropTable(name: "inventory_category");
            migrationBuilder.DropTable(name: "payment_allocation");
            migrationBuilder.DropTable(name: "purchase_return_line");
            migrationBuilder.DropTable(name: "stock_batch");
            migrationBuilder.DropTable(name: "supplier_ledger_entry");
            migrationBuilder.DropTable(name: "purchase_line");
            migrationBuilder.DropTable(name: "purchase_return");
            migrationBuilder.DropTable(name: "supplier_payment");
            migrationBuilder.DropTable(name: "purchase");

            migrationBuilder.DropIndex(name: "ix_stock_transfer_from_storage_location_id", table: "stock_transfer");
            migrationBuilder.DropIndex(name: "ix_stock_transfer_to_storage_location_id", table: "stock_transfer");
            migrationBuilder.DropCheckConstraint(name: "ck_transfer_distinct_locations", table: "stock_transfer");

            migrationBuilder.DropIndex(name: "ix_movement_batch_location", table: "stock_movement");
            migrationBuilder.DropIndex(name: "ix_movement_location_time", table: "stock_movement");
            migrationBuilder.DropIndex(name: "ix_movement_purchase_line", table: "stock_movement");
            migrationBuilder.DropIndex(name: "ix_stock_movement_purchase_return_line_id", table: "stock_movement");
            migrationBuilder.DropIndex(name: "ux_movement_reverses", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_cost_shape", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_purchase_link", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_reason", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_reason_shape", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_return_link", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_sale_link", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_sign", table: "stock_movement");
            migrationBuilder.DropCheckConstraint(name: "ck_movement_type", table: "stock_movement");

            migrationBuilder.DropCheckConstraint(name: "ck_settings_purchase_tax_mode", table: "restaurant_settings");
            migrationBuilder.DropCheckConstraint(name: "ck_settings_purchase_tax_rate_range", table: "restaurant_settings");
            migrationBuilder.DropCheckConstraint(name: "ck_settings_purchase_tax_shape", table: "restaurant_settings");

            migrationBuilder.DropIndex(name: "ix_inventory_item_category", table: "inventory_item");
            migrationBuilder.DropIndex(name: "ix_inventory_item_id", table: "inventory_item");
            migrationBuilder.DropIndex(name: "ix_inventory_item_preferred_supplier_id", table: "inventory_item");
            migrationBuilder.DropCheckConstraint(name: "ck_inventory_expiry_warning_days", table: "inventory_item");
            migrationBuilder.DropCheckConstraint(name: "ck_inventory_thresholds_non_negative", table: "inventory_item");

            migrationBuilder.DropCheckConstraint(name: "ck_stock_non_negative", table: "inventory_stock");
            migrationBuilder.DropCheckConstraint(name: "ck_stock_threshold_non_negative", table: "inventory_stock");

            // Rebuild the enum columns and copy the ids back before dropping anything.

            migrationBuilder.AddColumn<string>(
                name: "location",
                table: "inventory_stock",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "location",
                table: "stock_movement",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "from_location",
                table: "stock_transfer",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "to_location",
                table: "stock_transfer",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "kitchen_threshold_base",
                table: "inventory_item",
                type: "numeric(14,3)",
                precision: 14,
                scale: 3,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE inventory_stock s
                SET location = CASE WHEN l.is_sales_point THEN 'kitchen' ELSE 'store' END
                FROM storage_location l WHERE l.id = s.storage_location_id;

                UPDATE stock_movement m
                SET location = CASE WHEN l.is_sales_point THEN 'kitchen' ELSE 'store' END
                FROM storage_location l WHERE l.id = m.storage_location_id;

                UPDATE stock_transfer t
                SET from_location = CASE WHEN l.is_sales_point THEN 'kitchen' ELSE 'store' END
                FROM storage_location l WHERE l.id = t.from_storage_location_id;

                UPDATE stock_transfer t
                SET to_location = CASE WHEN l.is_sales_point THEN 'kitchen' ELSE 'store' END
                FROM storage_location l WHERE l.id = t.to_storage_location_id;

                UPDATE inventory_item i
                SET kitchen_threshold_base = s.min_threshold_base
                FROM inventory_stock s, storage_location l
                WHERE s.inventory_item_id = i.id
                  AND l.id = s.storage_location_id
                  AND l.is_sales_point
                  AND s.min_threshold_base IS NOT NULL;

                UPDATE stock_movement SET movement_type = 'purchase' WHERE movement_type = 'opening';
                """);

            migrationBuilder.DropPrimaryKey(name: "pk_inventory_stock", table: "inventory_stock");
            migrationBuilder.DropIndex(name: "ix_inventory_stock_storage_location_id_allows_negative", table: "inventory_stock");
            migrationBuilder.DropIndex(name: "ix_stock_location", table: "inventory_stock");

            migrationBuilder.DropColumn(name: "storage_location_id", table: "inventory_stock");
            migrationBuilder.DropColumn(name: "allows_negative", table: "inventory_stock");
            migrationBuilder.DropColumn(name: "min_threshold_base", table: "inventory_stock");
            migrationBuilder.DropColumn(name: "storage_location_id", table: "stock_movement");
            migrationBuilder.DropColumn(name: "purchase_line_id", table: "stock_movement");
            migrationBuilder.DropColumn(name: "purchase_return_line_id", table: "stock_movement");
            migrationBuilder.DropColumn(name: "reason", table: "stock_movement");
            migrationBuilder.DropColumn(name: "reverses_movement_id", table: "stock_movement");
            migrationBuilder.DropColumn(name: "stock_batch_id", table: "stock_movement");
            migrationBuilder.DropColumn(name: "from_storage_location_id", table: "stock_transfer");
            migrationBuilder.DropColumn(name: "to_storage_location_id", table: "stock_transfer");
            migrationBuilder.DropColumn(name: "inventory_category_id", table: "inventory_item");
            migrationBuilder.DropColumn(name: "expiry_warning_days", table: "inventory_item");
            migrationBuilder.DropColumn(name: "preferred_supplier_id", table: "inventory_item");
            migrationBuilder.DropColumn(name: "tracks_expiry", table: "inventory_item");
            migrationBuilder.DropColumn(name: "purchase_tax_enabled", table: "restaurant_settings");
            migrationBuilder.DropColumn(name: "purchase_tax_mode", table: "restaurant_settings");
            migrationBuilder.DropColumn(name: "purchase_tax_rate", table: "restaurant_settings");

            migrationBuilder.DropTable(name: "storage_location");
            migrationBuilder.DropTable(name: "supplier");

            migrationBuilder.AlterColumn<string>(
                name: "location", table: "inventory_stock", type: "character varying(10)",
                maxLength: 10, nullable: false, defaultValue: "",
                oldClrType: typeof(string), oldType: "character varying(10)", oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "location", table: "stock_movement", type: "character varying(10)",
                maxLength: 10, nullable: false, defaultValue: "",
                oldClrType: typeof(string), oldType: "character varying(10)", oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "from_location", table: "stock_transfer", type: "character varying(10)",
                maxLength: 10, nullable: false, defaultValue: "",
                oldClrType: typeof(string), oldType: "character varying(10)", oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "to_location", table: "stock_transfer", type: "character varying(10)",
                maxLength: 10, nullable: false, defaultValue: "",
                oldClrType: typeof(string), oldType: "character varying(10)", oldNullable: true);

            migrationBuilder.AddPrimaryKey(
                name: "pk_inventory_stock",
                table: "inventory_stock",
                columns: new[] { "inventory_item_id", "location" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_transfer_distinct_locations", table: "stock_transfer",
                sql: "from_location <> to_location");

            migrationBuilder.AddCheckConstraint(
                name: "ck_transfer_locations", table: "stock_transfer",
                sql: "from_location IN ('store', 'kitchen') AND to_location IN ('store', 'kitchen')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_cost_shape", table: "stock_movement",
                sql: "(movement_type = 'purchase' AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)\r\nOR (movement_type <> 'purchase' AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_location", table: "stock_movement",
                sql: "location IN ('store', 'kitchen')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_sale_link", table: "stock_movement",
                sql: "(movement_type = 'sale' AND order_item_id IS NOT NULL AND location = 'kitchen')\r\nOR (movement_type <> 'sale' AND order_item_id IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_sign", table: "stock_movement",
                sql: "(movement_type IN ('purchase', 'transfer_in') AND quantity_base > 0)\r\nOR (movement_type IN ('transfer_out', 'sale') AND quantity_base < 0)\r\nOR movement_type = 'adjustment'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_movement_type", table: "stock_movement",
                sql: "movement_type IN ('purchase', 'transfer_in', 'transfer_out', 'sale', 'adjustment')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_location", table: "inventory_stock",
                sql: "location IN ('store', 'kitchen')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_stock_store_non_negative", table: "inventory_stock",
                sql: "location = 'kitchen' OR quantity_base >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_thresholds_non_negative", table: "inventory_item",
                sql: "(reorder_threshold_base IS NULL OR reorder_threshold_base >= 0)\r\nAND (kitchen_threshold_base IS NULL OR kitchen_threshold_base >= 0)");
        }
    }
}