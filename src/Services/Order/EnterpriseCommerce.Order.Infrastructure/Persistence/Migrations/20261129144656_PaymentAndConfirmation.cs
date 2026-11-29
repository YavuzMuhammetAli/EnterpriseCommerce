using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Order.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PaymentAndConfirmation : Migration
    {
        /// <summary>The error Down raises instead of discarding payment requests or orders in a Phase 8 status.</summary>
        public const int PaymentDataExistsError = 50204;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_OrderStatusChanges_Status",
                table: "OrderStatusChanges");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_FailureReason",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_Status",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CheckoutSagas_State",
                table: "CheckoutSagas");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CheckoutSagas_StuckInState",
                table: "CheckoutSagas");

            migrationBuilder.CreateTable(
                name: "OrderPayments",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentMethod = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    PayBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    State = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderPayments", x => x.OrderId);
                    table.CheckConstraint("CK_OrderPayments_Accepted", "[State] = 'Requested' OR [PaymentId] IS NOT NULL");
                    table.CheckConstraint("CK_OrderPayments_PaymentMethod", "LEN([PaymentMethod]) > 0 AND [PaymentMethod] NOT LIKE '%[^a-z0-9-]%'");
                    table.CheckConstraint("CK_OrderPayments_State", "[State] IN ('Requested', 'Accepted', 'Succeeded', 'Failed')");
                    table.ForeignKey(
                        name: "FK_OrderPayments_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_OrderStatusChanges_Status",
                table: "OrderStatusChanges",
                sql: "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired', 'Confirmed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_FailureReason",
                table: "Orders",
                sql: "[FailureReason] IS NULL OR [FailureReason] IN ('InsufficientStock', 'ItemNotStocked', 'InventoryUnavailable', 'ReservationExpired', 'PaymentDeclined')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_Status",
                table: "Orders",
                sql: "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired', 'Confirmed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CheckoutSagas_State",
                table: "CheckoutSagas",
                sql: "[State] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'RequestingPayment', 'AwaitingPaymentResult', 'CommittingReservation', 'ReleasingReservation', 'Completed', 'Stuck')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CheckoutSagas_StuckInState",
                table: "CheckoutSagas",
                sql: "[StuckInState] IS NULL OR [StuckInState] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'RequestingPayment', 'AwaitingPaymentResult', 'CommittingReservation', 'ReleasingReservation', 'Completed', 'Stuck')");

            migrationBuilder.CreateIndex(
                name: "UX_OrderPayments_PaymentId",
                table: "OrderPayments",
                column: "PaymentId",
                unique: true,
                filter: "[PaymentId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A payment request may have charged a customer, and a confirmed order is paid: Down never discards them
            // (ADR-035), it refuses instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [OrderPayments]) OR EXISTS (SELECT 1 FROM [Orders] WHERE [Status] = 'Confirmed' OR [FailureReason] = 'PaymentDeclined') "
                + "OR EXISTS (SELECT 1 FROM [CheckoutSagas] WHERE [State] IN ('RequestingPayment', 'AwaitingPaymentResult', 'CommittingReservation') OR [StuckInState] IN ('RequestingPayment', 'AwaitingPaymentResult', 'CommittingReservation')) "
                + $"THROW {PaymentDataExistsError}, N'The Order database holds payment requests or paid orders; it is never rolled back by a migration.', 1;");

            migrationBuilder.DropTable(
                name: "OrderPayments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OrderStatusChanges_Status",
                table: "OrderStatusChanges");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_FailureReason",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_Status",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CheckoutSagas_State",
                table: "CheckoutSagas");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CheckoutSagas_StuckInState",
                table: "CheckoutSagas");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OrderStatusChanges_Status",
                table: "OrderStatusChanges",
                sql: "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_FailureReason",
                table: "Orders",
                sql: "[FailureReason] IS NULL OR [FailureReason] IN ('InsufficientStock', 'ItemNotStocked', 'InventoryUnavailable', 'ReservationExpired')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_Status",
                table: "Orders",
                sql: "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CheckoutSagas_State",
                table: "CheckoutSagas",
                sql: "[State] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'ReleasingReservation', 'Completed', 'Stuck')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CheckoutSagas_StuckInState",
                table: "CheckoutSagas",
                sql: "[StuckInState] IS NULL OR [StuckInState] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'ReleasingReservation', 'Completed', 'Stuck')");
        }
    }
}
