using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace RestaurantPos.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialFullSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameIndex(
                name: "ix_asp_net_users_waiter_code",
                table: "AspNetUsers",
                newName: "ux_user_waiter_code");

            migrationBuilder.AlterColumn<string>(
                name: "pin_hash",
                table: "AspNetUsers",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);

            migrationBuilder.CreateTable(
                name: "area",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    prefix = table.Column<string>(type: "character varying(5)", maxLength: 5, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_area", x => x.id);
                    table.CheckConstraint("ck_area_prefix_format", "prefix = upper(prefix) AND prefix !~ '\\s'");
                });

            migrationBuilder.CreateTable(
                name: "business_day",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    opened_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    closed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    opened_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    closed_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    next_order_num = table.Column<int>(type: "integer", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_business_day", x => x.id);
                    table.CheckConstraint("ck_business_day_closure", "(status = 'open' AND closed_at_utc IS NULL AND closed_by_user_id IS NULL)\r\nOR (status = 'closed' AND closed_at_utc IS NOT NULL AND closed_at_utc > opened_at_utc)");
                    table.CheckConstraint("ck_business_day_status", "status IN ('open', 'closed')");
                    table.CheckConstraint("ck_next_order_num_positive", "next_order_num >= 1");
                    table.ForeignKey(
                        name: "fk_business_day_asp_net_users_closed_by_user_id",
                        column: x => x.closed_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_business_day_asp_net_users_opened_by_user_id",
                        column: x => x.opened_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "deal",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name_eng = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    name_ur = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    price_paisa = table.Column<int>(type: "integer", nullable: false),
                    image_path = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    is_available = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deal", x => x.id);
                    table.CheckConstraint("ck_deal_price_non_negative", "price_paisa >= 0");
                });

            migrationBuilder.CreateTable(
                name: "expense_category",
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
                    table.PrimaryKey("pk_expense_category", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_item",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    unit_preset = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    purchase_unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    base_unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    units_per_purchase = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    reorder_threshold_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    kitchen_threshold_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    avg_cost_per_base_paisa = table.Column<decimal>(type: "numeric(14,4)", precision: 14, scale: 4, nullable: false, defaultValue: 0m),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_item", x => x.id);
                    table.CheckConstraint("ck_inventory_avg_cost_non_negative", "avg_cost_per_base_paisa >= 0");
                    table.CheckConstraint("ck_inventory_thresholds_non_negative", "(reorder_threshold_base IS NULL OR reorder_threshold_base >= 0)\r\nAND (kitchen_threshold_base IS NULL OR kitchen_threshold_base >= 0)");
                    table.CheckConstraint("ck_inventory_unit_preset", "unit_preset IN ('kg_g', 'litre_ml', 'dozen_pcs', 'kg_only', 'litre_only', 'pcs_only', 'pack_pcs', 'custom')");
                    table.CheckConstraint("ck_inventory_units_positive", "units_per_purchase > 0");
                });

            migrationBuilder.CreateTable(
                name: "menu_category",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name_eng = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    name_ur = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_menu_category", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "restaurant_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    restaurant_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    address = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    logo_path = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    service_charge_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    service_charge_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    service_charge_amount_paisa = table.Column<int>(type: "integer", nullable: true),
                    tax_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    tax_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    tax_amount_paisa = table.Column<int>(type: "integer", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_restaurant_settings", x => x.id);
                    table.CheckConstraint("ck_rates_range", "(service_charge_rate IS NULL OR (service_charge_rate >= 0 AND service_charge_rate <= 100))\r\nAND (tax_rate IS NULL OR (tax_rate >= 0 AND tax_rate <= 100))");
                    table.CheckConstraint("ck_service_charge_shape", "(service_charge_type = 'percent' AND service_charge_rate IS NOT NULL AND service_charge_amount_paisa IS NULL)\r\nOR (service_charge_type = 'amount' AND service_charge_amount_paisa IS NOT NULL AND service_charge_rate IS NULL)\r\nOR (service_charge_type = 'none' AND service_charge_rate IS NULL AND service_charge_amount_paisa IS NULL)");
                    table.CheckConstraint("ck_settings_amounts_non_negative", "(service_charge_amount_paisa IS NULL OR service_charge_amount_paisa >= 0)\r\nAND (tax_amount_paisa IS NULL OR tax_amount_paisa >= 0)");
                    table.CheckConstraint("ck_settings_charge_types", "service_charge_type IN ('none', 'percent', 'amount') AND tax_type IN ('none', 'percent', 'amount')");
                    table.CheckConstraint("ck_settings_singleton", "id = 1");
                    table.CheckConstraint("ck_tax_shape", "(tax_type = 'percent' AND tax_rate IS NOT NULL AND tax_amount_paisa IS NULL)\r\nOR (tax_type = 'amount' AND tax_amount_paisa IS NOT NULL AND tax_rate IS NULL)\r\nOR (tax_type = 'none' AND tax_rate IS NULL AND tax_amount_paisa IS NULL)");
                });

            migrationBuilder.CreateTable(
                name: "area_waiter",
                columns: table => new
                {
                    area_id = table.Column<int>(type: "integer", nullable: false),
                    waiter_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_area_waiter", x => new { x.area_id, x.waiter_id });
                    table.ForeignKey(
                        name: "fk_area_waiter_area_area_id",
                        column: x => x.area_id,
                        principalTable: "area",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_area_waiter_asp_net_users_waiter_id",
                        column: x => x.waiter_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dining_table",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    area_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dining_table", x => x.id);
                    table.UniqueConstraint("ux_dining_table_id_area", x => new { x.id, x.area_id });
                    table.ForeignKey(
                        name: "fk_dining_table_area_area_id",
                        column: x => x.area_id,
                        principalTable: "area",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "expense",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    expense_category_id = table.Column<int>(type: "integer", nullable: false),
                    expense_date = table.Column<DateOnly>(type: "date", nullable: false),
                    amount_paisa = table.Column<int>(type: "integer", nullable: false),
                    payment_status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    paid_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    vendor_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expense", x => x.id);
                    table.CheckConstraint("ck_expense_amount_positive", "amount_paisa > 0");
                    table.CheckConstraint("ck_expense_paid_shape", "(payment_status = 'paid' AND paid_at_utc IS NOT NULL)\r\nOR (payment_status = 'unpaid' AND paid_at_utc IS NULL)");
                    table.CheckConstraint("ck_expense_payment_status", "payment_status IN ('paid', 'unpaid')");
                    table.ForeignKey(
                        name: "fk_expense_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_expense_expense_category_expense_category_id",
                        column: x => x.expense_category_id,
                        principalTable: "expense_category",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "inventory_stock",
                columns: table => new
                {
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    location = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false, defaultValue: 0m),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_stock", x => new { x.inventory_item_id, x.location });
                    table.CheckConstraint("ck_stock_location", "location IN ('store', 'kitchen')");
                    table.CheckConstraint("ck_stock_store_non_negative", "location = 'kitchen' OR quantity_base >= 0");
                    table.ForeignKey(
                        name: "fk_inventory_stock_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "stock_transfer",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    from_location = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    to_location = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    quantity_entered = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    entered_unit_snapshot = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    notes = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stock_transfer", x => x.id);
                    table.CheckConstraint("ck_transfer_distinct_locations", "from_location <> to_location");
                    table.CheckConstraint("ck_transfer_locations", "from_location IN ('store', 'kitchen') AND to_location IN ('store', 'kitchen')");
                    table.CheckConstraint("ck_transfer_quantity_positive", "quantity_base > 0");
                    table.ForeignKey(
                        name: "fk_stock_transfer_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_stock_transfer_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "menu_item",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    menu_category_id = table.Column<int>(type: "integer", nullable: false),
                    name_eng = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    name_ur = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    image_path = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    is_available = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_menu_item", x => x.id);
                    table.ForeignKey(
                        name: "fk_menu_item_menu_category_menu_category_id",
                        column: x => x.menu_category_id,
                        principalTable: "menu_category",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "customer_order",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    business_day_id = table.Column<int>(type: "integer", nullable: false),
                    order_num = table.Column<int>(type: "integer", nullable: false),
                    order_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    area_id = table.Column<int>(type: "integer", nullable: true),
                    dining_table_id = table.Column<int>(type: "integer", nullable: true),
                    taken_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    subtotal_paisa = table.Column<int>(type: "integer", nullable: false),
                    discount_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    discount_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    discount_paisa = table.Column<int>(type: "integer", nullable: false),
                    service_charge_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    service_charge_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    service_charge_paisa = table.Column<int>(type: "integer", nullable: false),
                    tax_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    tax_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    tax_paisa = table.Column<int>(type: "integer", nullable: false),
                    rounding_adjustment_paisa = table.Column<int>(type: "integer", nullable: false),
                    total_paisa = table.Column<int>(type: "integer", nullable: false),
                    notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    confirmed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ready_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    served_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    completed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    cancel_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    voided_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    voided_business_day_id = table.Column<int>(type: "integer", nullable: true),
                    void_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_customer_order", x => x.id);
                    table.CheckConstraint("ck_order_amounts_non_negative", "subtotal_paisa >= 0 AND discount_paisa >= 0 AND service_charge_paisa >= 0\r\nAND tax_paisa >= 0 AND total_paisa >= 0");
                    table.CheckConstraint("ck_order_area_by_type", "(order_type = 'dine_in' AND area_id IS NOT NULL)\r\nOR (order_type = 'take_away' AND area_id IS NULL AND dining_table_id IS NULL)");
                    table.CheckConstraint("ck_order_cancelled_shape", "(status = 'cancelled' AND cancelled_at_utc IS NOT NULL AND cancelled_by_user_id IS NOT NULL)\r\nOR (status <> 'cancelled' AND cancelled_at_utc IS NULL AND cancelled_by_user_id IS NULL)");
                    table.CheckConstraint("ck_order_charge_types", "discount_type IN ('none', 'percent', 'amount') AND service_charge_type IN ('none', 'percent', 'amount') AND tax_type IN ('none', 'percent', 'amount')");
                    table.CheckConstraint("ck_order_discount_cap", "discount_paisa <= subtotal_paisa");
                    table.CheckConstraint("ck_order_discount_shape", "(discount_type = 'percent' AND discount_rate IS NOT NULL)\r\nOR (discount_type <> 'percent' AND discount_rate IS NULL)");
                    table.CheckConstraint("ck_order_num_positive", "order_num >= 1");
                    table.CheckConstraint("ck_order_rounding_range", "rounding_adjustment_paisa >= 0 AND rounding_adjustment_paisa <= 99");
                    table.CheckConstraint("ck_order_service_charge_shape", "(service_charge_type = 'percent' AND service_charge_rate IS NOT NULL)\r\nOR (service_charge_type <> 'percent' AND service_charge_rate IS NULL)");
                    table.CheckConstraint("ck_order_status", "status IN ('pending', 'preparing', 'ready', 'served', 'completed', 'cancelled')");
                    table.CheckConstraint("ck_order_tax_shape", "(tax_type = 'percent' AND tax_rate IS NOT NULL)\r\nOR (tax_type <> 'percent' AND tax_rate IS NULL)");
                    table.CheckConstraint("ck_order_total_whole_rupees", "total_paisa % 100 = 0");
                    table.CheckConstraint("ck_order_type", "order_type IN ('dine_in', 'take_away')");
                    table.CheckConstraint("ck_order_voided_shape", "(is_voided AND status = 'completed' AND voided_at_utc IS NOT NULL\r\n    AND voided_by_user_id IS NOT NULL AND voided_business_day_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL\r\n    AND voided_business_day_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_customer_order_area_area_id",
                        column: x => x.area_id,
                        principalTable: "area",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_asp_net_users_cancelled_by_user_id",
                        column: x => x.cancelled_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_asp_net_users_taken_by_user_id",
                        column: x => x.taken_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_asp_net_users_voided_by_user_id",
                        column: x => x.voided_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_business_day_business_day_id",
                        column: x => x.business_day_id,
                        principalTable: "business_day",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_business_day_voided_business_day_id",
                        column: x => x.voided_business_day_id,
                        principalTable: "business_day",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_customer_order_dining_table_id_area_id",
                        columns: x => new { x.dining_table_id, x.area_id },
                        principalTable: "dining_table",
                        principalColumns: new[] { "id", "area_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "menu_item_variant",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    menu_item_id = table.Column<int>(type: "integer", nullable: false),
                    name_eng = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    name_ur = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    price_paisa = table.Column<int>(type: "integer", nullable: false),
                    is_default = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_available = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_menu_item_variant", x => x.id);
                    table.CheckConstraint("ck_variant_price_non_negative", "price_paisa >= 0");
                    table.ForeignKey(
                        name: "fk_menu_item_variant_menu_item_menu_item_id",
                        column: x => x.menu_item_id,
                        principalTable: "menu_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "deal_item",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    deal_id = table.Column<int>(type: "integer", nullable: false),
                    menu_item_variant_id = table.Column<int>(type: "integer", nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deal_item", x => x.id);
                    table.CheckConstraint("ck_deal_item_quantity_positive", "quantity > 0");
                    table.ForeignKey(
                        name: "fk_deal_item_deal_deal_id",
                        column: x => x.deal_id,
                        principalTable: "deal",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_deal_item_menu_item_variants_menu_item_variant_id",
                        column: x => x.menu_item_variant_id,
                        principalTable: "menu_item_variant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "order_item",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    order_id = table.Column<int>(type: "integer", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    line_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    parent_order_item_id = table.Column<int>(type: "integer", nullable: true),
                    menu_item_id = table.Column<int>(type: "integer", nullable: true),
                    menu_item_variant_id = table.Column<int>(type: "integer", nullable: true),
                    deal_id = table.Column<int>(type: "integer", nullable: true),
                    item_name_snapshot = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    item_name_ur_snapshot = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    variant_name_snapshot = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    deal_name_snapshot = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    unit_price_paisa = table.Column<int>(type: "integer", nullable: false),
                    total_price_paisa = table.Column<int>(type: "integer", nullable: false),
                    notes = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    kot_printed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    kot_batch_no = table.Column<int>(type: "integer", nullable: true),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    voided_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    void_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    stock_deducted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_order_item", x => x.id);
                    table.CheckConstraint("ck_order_item_component_shape", "(line_type = 'deal_component' AND parent_order_item_id IS NOT NULL\r\n    AND unit_price_paisa = 0 AND total_price_paisa = 0\r\n    AND menu_item_id IS NOT NULL AND item_name_snapshot IS NOT NULL)\r\nOR (line_type <> 'deal_component' AND parent_order_item_id IS NULL)");
                    table.CheckConstraint("ck_order_item_deal_header_shape", "(line_type = 'deal_header' AND deal_id IS NOT NULL\r\n    AND deal_name_snapshot IS NOT NULL AND menu_item_id IS NULL)\r\nOR (line_type <> 'deal_header' AND deal_name_snapshot IS NULL)");
                    table.CheckConstraint("ck_order_item_deduction_after_kot", "stock_deducted_at_utc IS NULL OR kot_printed_at_utc IS NOT NULL");
                    table.CheckConstraint("ck_order_item_kot_batch", "(kot_printed_at_utc IS NULL AND kot_batch_no IS NULL)\r\nOR (kot_printed_at_utc IS NOT NULL AND kot_batch_no IS NOT NULL AND kot_batch_no >= 1)");
                    table.CheckConstraint("ck_order_item_line_type", "line_type IN ('item', 'deal_header', 'deal_component')");
                    table.CheckConstraint("ck_order_item_plain_shape", "(line_type = 'item' AND menu_item_id IS NOT NULL AND item_name_snapshot IS NOT NULL)\r\nOR line_type <> 'item'");
                    table.CheckConstraint("ck_order_item_quantity_positive", "quantity > 0");
                    table.CheckConstraint("ck_order_item_total", "total_price_paisa = unit_price_paisa * quantity");
                    table.CheckConstraint("ck_order_item_voided_shape", "(is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)\r\nOR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_order_item_asp_net_users_voided_by_user_id",
                        column: x => x.voided_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_order_item_customer_order_order_id",
                        column: x => x.order_id,
                        principalTable: "customer_order",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_order_item_deal_deal_id",
                        column: x => x.deal_id,
                        principalTable: "deal",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_order_item_menu_item_menu_item_id",
                        column: x => x.menu_item_id,
                        principalTable: "menu_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_order_item_menu_item_variant_menu_item_variant_id",
                        column: x => x.menu_item_variant_id,
                        principalTable: "menu_item_variant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_order_item_order_item_parent_order_item_id",
                        column: x => x.parent_order_item_id,
                        principalTable: "order_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipe_line",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    menu_item_variant_id = table.Column<int>(type: "integer", nullable: false),
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_recipe_line", x => x.id);
                    table.CheckConstraint("ck_recipe_quantity_positive", "quantity_base > 0");
                    table.ForeignKey(
                        name: "fk_recipe_line_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_recipe_line_menu_item_variant_menu_item_variant_id",
                        column: x => x.menu_item_variant_id,
                        principalTable: "menu_item_variant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "stock_movement",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    inventory_item_id = table.Column<int>(type: "integer", nullable: false),
                    location = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    movement_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    quantity_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    quantity_entered = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    entered_unit_snapshot = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    units_per_purchase_snapshot = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: true),
                    balance_after_base = table.Column<decimal>(type: "numeric(14,3)", precision: 14, scale: 3, nullable: false),
                    total_cost_paisa = table.Column<int>(type: "integer", nullable: true),
                    unit_cost_paisa = table.Column<decimal>(type: "numeric(14,4)", precision: 14, scale: 4, nullable: true),
                    stock_transfer_id = table.Column<int>(type: "integer", nullable: true),
                    order_item_id = table.Column<int>(type: "integer", nullable: true),
                    notes = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stock_movement", x => x.id);
                    table.CheckConstraint("ck_movement_cost_non_negative", "(total_cost_paisa IS NULL OR total_cost_paisa >= 0)\r\nAND (unit_cost_paisa IS NULL OR unit_cost_paisa >= 0)");
                    table.CheckConstraint("ck_movement_cost_shape", "(movement_type = 'purchase' AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)\r\nOR (movement_type <> 'purchase' AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)");
                    table.CheckConstraint("ck_movement_location", "location IN ('store', 'kitchen')");
                    table.CheckConstraint("ck_movement_quantity_nonzero", "quantity_base <> 0");
                    table.CheckConstraint("ck_movement_sale_link", "(movement_type = 'sale' AND order_item_id IS NOT NULL AND location = 'kitchen')\r\nOR (movement_type <> 'sale' AND order_item_id IS NULL)");
                    table.CheckConstraint("ck_movement_sign", "(movement_type IN ('purchase', 'transfer_in') AND quantity_base > 0)\r\nOR (movement_type IN ('transfer_out', 'sale') AND quantity_base < 0)\r\nOR movement_type = 'adjustment'");
                    table.CheckConstraint("ck_movement_transfer_link", "(movement_type IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NOT NULL)\r\nOR (movement_type NOT IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NULL)");
                    table.CheckConstraint("ck_movement_type", "movement_type IN ('purchase', 'transfer_in', 'transfer_out', 'sale', 'adjustment')");
                    table.ForeignKey(
                        name: "fk_stock_movement_asp_net_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_stock_movement_inventory_item_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_stock_movement_order_item_order_item_id",
                        column: x => x.order_item_id,
                        principalTable: "order_item",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_stock_movement_stock_transfers_stock_transfer_id",
                        column: x => x.stock_transfer_id,
                        principalTable: "stock_transfer",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_area_name",
                table: "area",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_area_prefix",
                table: "area",
                column: "prefix",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_area_waiter_waiter",
                table: "area_waiter",
                column: "waiter_id");

            migrationBuilder.CreateIndex(
                name: "ix_business_day_closed_by_user_id",
                table: "business_day",
                column: "closed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_business_day_date",
                table: "business_day",
                column: "business_date");

            migrationBuilder.CreateIndex(
                name: "ix_business_day_opened_by_user_id",
                table: "business_day",
                column: "opened_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_one_open_day",
                table: "business_day",
                column: "status",
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.CreateIndex(
                name: "ix_customer_order_area_id",
                table: "customer_order",
                column: "area_id");

            migrationBuilder.CreateIndex(
                name: "ix_customer_order_cancelled_by_user_id",
                table: "customer_order",
                column: "cancelled_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_customer_order_dining_table_id_area_id",
                table: "customer_order",
                columns: new[] { "dining_table_id", "area_id" });

            migrationBuilder.CreateIndex(
                name: "ix_customer_order_voided_business_day_id",
                table: "customer_order",
                column: "voided_business_day_id");

            migrationBuilder.CreateIndex(
                name: "ix_customer_order_voided_by_user_id",
                table: "customer_order",
                column: "voided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_business_day",
                table: "customer_order",
                column: "business_day_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_status",
                table: "customer_order",
                column: "status",
                filter: "status NOT IN ('completed', 'cancelled')");

            migrationBuilder.CreateIndex(
                name: "ix_order_taken_by",
                table: "customer_order",
                column: "taken_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_open_order_per_table",
                table: "customer_order",
                column: "dining_table_id",
                unique: true,
                filter: "dining_table_id IS NOT NULL AND status NOT IN ('completed', 'cancelled')");

            migrationBuilder.CreateIndex(
                name: "ux_order_day_num",
                table: "customer_order",
                columns: new[] { "business_day_id", "order_num" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_deal_name_eng",
                table: "deal",
                column: "name_eng",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_deal_item_menu_item_variant_id",
                table: "deal_item",
                column: "menu_item_variant_id");

            migrationBuilder.CreateIndex(
                name: "ux_deal_item_deal_variant",
                table: "deal_item",
                columns: new[] { "deal_id", "menu_item_variant_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_dining_table_area_name",
                table: "dining_table",
                columns: new[] { "area_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_expense_category",
                table: "expense",
                column: "expense_category_id");

            migrationBuilder.CreateIndex(
                name: "ix_expense_created_by_user_id",
                table: "expense",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_expense_expense_date",
                table: "expense",
                column: "expense_date");

            migrationBuilder.CreateIndex(
                name: "ix_expense_expense_date1",
                table: "expense",
                column: "expense_date",
                filter: "payment_status = 'unpaid'");

            migrationBuilder.CreateIndex(
                name: "ux_expense_category_name",
                table: "expense_category",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_inventory_item_name",
                table: "inventory_item",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_menu_category_name_eng",
                table: "menu_category",
                column: "name_eng",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_menu_item_category_name",
                table: "menu_item",
                columns: new[] { "menu_category_id", "name_eng" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_variant_default_per_item",
                table: "menu_item_variant",
                column: "menu_item_id",
                unique: true,
                filter: "is_default");

            migrationBuilder.CreateIndex(
                name: "ux_variant_item_name",
                table: "menu_item_variant",
                columns: new[] { "menu_item_id", "name_eng" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_order_item_deal_id",
                table: "order_item",
                column: "deal_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_menu_item",
                table: "order_item",
                column: "menu_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_menu_item_variant_id",
                table: "order_item",
                column: "menu_item_variant_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_order",
                table: "order_item",
                columns: new[] { "order_id", "line_no" });

            migrationBuilder.CreateIndex(
                name: "ix_order_item_order_id",
                table: "order_item",
                column: "order_id",
                filter: "kot_printed_at_utc IS NOT NULL AND stock_deducted_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_order_id1",
                table: "order_item",
                column: "order_id",
                filter: "kot_printed_at_utc IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_parent",
                table: "order_item",
                column: "parent_order_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_order_item_voided_by_user_id",
                table: "order_item",
                column: "voided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_recipe_inventory_item",
                table: "recipe_line",
                column: "inventory_item_id");

            migrationBuilder.CreateIndex(
                name: "ux_recipe_variant_item",
                table: "recipe_line",
                columns: new[] { "menu_item_variant_id", "inventory_item_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_movement_item_time",
                table: "stock_movement",
                columns: new[] { "inventory_item_id", "created_at_utc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_movement_order_item",
                table: "stock_movement",
                column: "order_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_movement_type_time",
                table: "stock_movement",
                columns: new[] { "movement_type", "created_at_utc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_stock_movement_created_by_user_id",
                table: "stock_movement",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_stock_movement_stock_transfer_id",
                table: "stock_movement",
                column: "stock_transfer_id");

            migrationBuilder.CreateIndex(
                name: "ix_stock_transfer_created_by_user_id",
                table: "stock_transfer",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_item_time",
                table: "stock_transfer",
                columns: new[] { "inventory_item_id", "created_at_utc" },
                descending: new[] { false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "area_waiter");

            migrationBuilder.DropTable(
                name: "deal_item");

            migrationBuilder.DropTable(
                name: "expense");

            migrationBuilder.DropTable(
                name: "inventory_stock");

            migrationBuilder.DropTable(
                name: "recipe_line");

            migrationBuilder.DropTable(
                name: "restaurant_settings");

            migrationBuilder.DropTable(
                name: "stock_movement");

            migrationBuilder.DropTable(
                name: "expense_category");

            migrationBuilder.DropTable(
                name: "order_item");

            migrationBuilder.DropTable(
                name: "stock_transfer");

            migrationBuilder.DropTable(
                name: "customer_order");

            migrationBuilder.DropTable(
                name: "deal");

            migrationBuilder.DropTable(
                name: "menu_item_variant");

            migrationBuilder.DropTable(
                name: "inventory_item");

            migrationBuilder.DropTable(
                name: "business_day");

            migrationBuilder.DropTable(
                name: "dining_table");

            migrationBuilder.DropTable(
                name: "menu_item");

            migrationBuilder.DropTable(
                name: "area");

            migrationBuilder.DropTable(
                name: "menu_category");

            migrationBuilder.RenameIndex(
                name: "ux_user_waiter_code",
                table: "AspNetUsers",
                newName: "ix_asp_net_users_waiter_code");

            migrationBuilder.AlterColumn<string>(
                name: "pin_hash",
                table: "AspNetUsers",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255,
                oldNullable: true);
        }
    }
}
