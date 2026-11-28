using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Order.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialOrderSchema : Migration
    {
        /// <summary>The error Down raises instead of discarding orders, unfinished sagas or unpublished events.</summary>
        public const int OrderDataExistsError = 50200;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "OrderNumbers");

            migrationBuilder.CreateTable(
                name: "Orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderNumber = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false),
                    CustomerSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    MerchantTenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    FailureReason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    ClosedReason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    Currency = table.Column<string>(type: "char(3)", nullable: false),
                    Subtotal = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    Total = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    LineCount = table.Column<int>(type: "int", nullable: false),
                    CartId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CartVersion = table.Column<int>(type: "int", nullable: false),
                    CartClaimActive = table.Column<bool>(type: "bit", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    RequestFingerprint = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    PaymentDueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Orders", x => x.Id);
                    table.CheckConstraint("CK_Orders_CartVersion", "[CartVersion] >= 1");
                    table.CheckConstraint("CK_Orders_ClosedReason", "[ClosedReason] IS NULL OR [ClosedReason] IN ('CustomerRequested', 'PaymentWindowElapsed', 'ReservationExpired')");
                    table.CheckConstraint("CK_Orders_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
                    table.CheckConstraint("CK_Orders_CustomerSubject", "LEN([CustomerSubject]) > 0");
                    table.CheckConstraint("CK_Orders_FailedHasReason", "[Status] <> 'CheckoutFailed' OR ([FailureReason] IS NOT NULL AND [CartClaimActive] = 0 AND [ClosedAt] IS NOT NULL)");
                    table.CheckConstraint("CK_Orders_FailureReason", "[FailureReason] IS NULL OR [FailureReason] IN ('InsufficientStock', 'ItemNotStocked', 'InventoryUnavailable', 'ReservationExpired')");
                    table.CheckConstraint("CK_Orders_Fingerprint", "DATALENGTH([RequestFingerprint]) = 32");
                    table.CheckConstraint("CK_Orders_LineCount", "[LineCount] BETWEEN 1 AND 50");
                    table.CheckConstraint("CK_Orders_OrderNumber", "[OrderNumber] LIKE 'EC-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'");
                    table.CheckConstraint("CK_Orders_ReasonMatchesStatus", "([FailureReason] IS NULL OR [Status] = 'CheckoutFailed') AND ([ClosedReason] IS NULL OR [Status] IN ('Cancelled', 'Expired'))");
                    table.CheckConstraint("CK_Orders_Status", "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired')");
                    table.CheckConstraint("CK_Orders_Totals", "[Subtotal] > 0 AND [Subtotal] <= 4950000000000 AND [Total] = [Subtotal]");
                    table.CheckConstraint("CK_Orders_Version", "[Version] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "OutboxMessages",
                columns: table => new
                {
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Topic = table.Column<string>(type: "varchar(249)", unicode: false, maxLength: 249, nullable: false),
                    MessageKey = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    EventType = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false),
                    EventVersion = table.Column<int>(type: "int", nullable: false),
                    Envelope = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutboxMessages", x => x.Sequence)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("CK_OutboxMessages_Attempts", "[Attempts] >= 0");
                    table.CheckConstraint("CK_OutboxMessages_EnvelopeSize", "DATALENGTH(CAST([Envelope] COLLATE Latin1_General_100_BIN2_UTF8 AS varchar(max))) <= 65536");
                    table.CheckConstraint("CK_OutboxMessages_EventVersion", "[EventVersion] > 0");
                });

            migrationBuilder.CreateTable(
                name: "CheckoutSagas",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    State = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: false),
                    StuckInState = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    StepStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastFailureCategory = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    CartCompletion = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    CartCompletionAttempts = table.Column<int>(type: "int", nullable: false),
                    CartCompletionDueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LeaseOwner = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckoutSagas", x => x.OrderId);
                    table.CheckConstraint("CK_CheckoutSagas_Attempts", "[Attempts] >= 0 AND [CartCompletionAttempts] >= 0");
                    table.CheckConstraint("CK_CheckoutSagas_CartCompletion", "[CartCompletion] IN ('Pending', 'Done', 'Abandoned')");
                    table.CheckConstraint("CK_CheckoutSagas_Completed", "[State] <> 'Completed' OR ([CompletedAt] IS NOT NULL AND [NextAttemptAt] IS NULL)");
                    table.CheckConstraint("CK_CheckoutSagas_State", "[State] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'ReleasingReservation', 'Completed', 'Stuck')");
                    table.CheckConstraint("CK_CheckoutSagas_StuckInState", "[StuckInState] IS NULL OR [StuckInState] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'AwaitingPayment', 'ReleasingReservation', 'Completed', 'Stuck')");
                    table.ForeignKey(
                        name: "FK_CheckoutSagas_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrderLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Sku = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ImageUrl = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: true),
                    ImageAltText = table.Column<string>(type: "nvarchar(250)", maxLength: 250, nullable: true),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    LineTotal = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "char(3)", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Options = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderLines", x => x.Id);
                    table.CheckConstraint("CK_OrderLines_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
                    table.CheckConstraint("CK_OrderLines_LineNumber", "[LineNumber] BETWEEN 1 AND 50");
                    table.CheckConstraint("CK_OrderLines_LineTotal", "[LineTotal] = [UnitPrice] * [Quantity]");
                    table.CheckConstraint("CK_OrderLines_Name", "LEN([Name]) > 0");
                    table.CheckConstraint("CK_OrderLines_Quantity", "[Quantity] BETWEEN 1 AND 99");
                    table.CheckConstraint("CK_OrderLines_Sku", "LEN([Sku]) > 0");
                    table.CheckConstraint("CK_OrderLines_UnitPrice", "[UnitPrice] > 0 AND [UnitPrice] <= 1000000000");
                    table.ForeignKey(
                        name: "FK_OrderLines_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrderReservations",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    Reference = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    ExpiresInSeconds = table.Column<int>(type: "int", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    InventoryVersion = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderReservations", x => x.OrderId);
                    table.CheckConstraint("CK_OrderReservations_Lifetime", "[ExpiresInSeconds] BETWEEN 60 AND 86400");
                    table.CheckConstraint("CK_OrderReservations_Recorded", "([Status] = 'Unknown') OR ([ReservationId] IS NOT NULL AND [ExpiresAt] IS NOT NULL)");
                    table.CheckConstraint("CK_OrderReservations_Status", "[Status] IN ('Unknown', 'Active', 'Committed', 'Released', 'Expired')");
                    table.ForeignKey(
                        name: "FK_OrderReservations_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrderStatusChanges",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderVersion = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderStatusChanges", x => new { x.OrderId, x.OrderVersion });
                    table.CheckConstraint("CK_OrderStatusChanges_Status", "[Status] IN ('Pending', 'AwaitingPayment', 'CheckoutFailed', 'Cancelled', 'Expired')");
                    table.ForeignKey(
                        name: "FK_OrderStatusChanges_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CheckoutSagaAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Step = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: false),
                    Result = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    FailureCategory = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckoutSagaAttempts", x => x.Id);
                    table.CheckConstraint("CK_CheckoutSagaAttempts_Result", "[Result] IN ('Advanced', 'Retrying', 'Stuck', 'Skipped')");
                    table.ForeignKey(
                        name: "FK_CheckoutSagaAttempts_CheckoutSagas_OrderId",
                        column: x => x.OrderId,
                        principalTable: "CheckoutSagas",
                        principalColumn: "OrderId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrderReservationLines",
                columns: table => new
                {
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InventoryItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderReservationLines", x => new { x.OrderId, x.VariantId });
                    table.CheckConstraint("CK_OrderReservationLines_Quantity", "[Quantity] >= 1");
                    table.ForeignKey(
                        name: "FK_OrderReservationLines_OrderReservations_OrderId",
                        column: x => x.OrderId,
                        principalTable: "OrderReservations",
                        principalColumn: "OrderId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutSagaAttempts_OrderId",
                table: "CheckoutSagaAttempts",
                columns: new[] { "OrderId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutSagas_DueAt",
                table: "CheckoutSagas",
                column: "DueAt",
                filter: "[DueAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CheckoutSagas_State",
                table: "CheckoutSagas",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "UX_OrderLines_OrderId_LineNumber",
                table: "OrderLines",
                columns: new[] { "OrderId", "LineNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_OrderLines_OrderId_VariantId",
                table: "OrderLines",
                columns: new[] { "OrderId", "VariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderReservations_ReservationId",
                table: "OrderReservations",
                column: "ReservationId",
                filter: "[ReservationId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_CustomerSubject_CreatedAt",
                table: "Orders",
                columns: new[] { "CustomerSubject", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_Status_UpdatedAt",
                table: "Orders",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_Orders_ActiveCartClaim",
                table: "Orders",
                columns: new[] { "CustomerSubject", "CartId", "CartVersion" },
                unique: true,
                filter: "[CartClaimActive] = 1");

            migrationBuilder.CreateIndex(
                name: "UX_Orders_CustomerSubject_IdempotencyKey",
                table: "Orders",
                columns: new[] { "CustomerSubject", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Orders_OrderNumber",
                table: "Orders",
                column: "OrderNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Pending",
                table: "OutboxMessages",
                column: "Sequence",
                filter: "[PublishedAt] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Published",
                table: "OutboxMessages",
                column: "PublishedAt",
                filter: "[PublishedAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_OutboxMessages_EventId_EventVersion",
                table: "OutboxMessages",
                columns: new[] { "EventId", "EventVersion" },
                unique: true);

            // Order lines are immutable snapshots (ADR-013 rule 5, ADR-031 section 5), and the status history is
            // append-only: no code path updates or deletes them, and the database refuses it too.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_OrderLines_Immutable]
                ON [dbo].[OrderLines]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 50201, N'Order lines are immutable.', 1;
                END
                """);
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_OrderStatusChanges_AppendOnly]
                ON [dbo].[OrderStatusChanges]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 50202, N'The order status history is append-only.', 1;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down is a development rollback of an empty database only. Orders, their history, unfinished checkout
            // sagas (which may still hold Inventory reservations) and committed but unpublished events are never
            // discarded by a migration (ADR-031 section 7, ADR-023 section 5): Down refuses instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [Orders]) OR EXISTS (SELECT 1 FROM [OutboxMessages] WHERE [PublishedAt] IS NULL) "
                + $"THROW {OrderDataExistsError}, N'The Order database holds orders or unpublished events; it is never rolled back by a migration.', 1;");
            migrationBuilder.DropTable(
                name: "CheckoutSagaAttempts");

            migrationBuilder.DropTable(
                name: "OrderLines");

            migrationBuilder.DropTable(
                name: "OrderReservationLines");

            migrationBuilder.DropTable(
                name: "OrderStatusChanges");

            migrationBuilder.DropTable(
                name: "OutboxMessages");

            migrationBuilder.DropTable(
                name: "CheckoutSagas");

            migrationBuilder.DropTable(
                name: "OrderReservations");

            migrationBuilder.DropTable(
                name: "Orders");

            migrationBuilder.DropSequence(
                name: "OrderNumbers");
        }
    }
}
