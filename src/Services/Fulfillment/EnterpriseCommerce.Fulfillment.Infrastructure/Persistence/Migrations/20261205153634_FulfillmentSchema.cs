using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FulfillmentSchema : Migration
    {
        /// <summary>Raised by <see cref="Down"/> while fulfillments or order intakes exist.</summary>
        public const int FulfillmentDataExistsError = 50403;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Fulfillments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderNumber = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false),
                    CustomerSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Currency = table.Column<string>(type: "char(3)", nullable: false),
                    OrderConfirmedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    InterventionRequired = table.Column<bool>(type: "bit", nullable: false),
                    InterventionReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Fulfillments", x => x.Id);
                    table.CheckConstraint("CK_Fulfillments_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
                    table.CheckConstraint("CK_Fulfillments_CustomerSubject", "LEN([CustomerSubject]) > 0");
                    table.CheckConstraint("CK_Fulfillments_Intervention", "([InterventionRequired] = 1 AND [InterventionReason] IS NOT NULL AND [Status] IN ('Shipped', 'Delivered')) OR ([InterventionRequired] = 0 AND [InterventionReason] IS NULL)");
                    table.CheckConstraint("CK_Fulfillments_OrderNumber", "[OrderNumber] LIKE 'EC-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'");
                    table.CheckConstraint("CK_Fulfillments_Status", "[Status] IN ('Pending', 'Preparing', 'Packed', 'Shipped', 'Delivered', 'Cancelled')");
                    table.CheckConstraint("CK_Fulfillments_Version", "[Version] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "OrderIntakes",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderNumber = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false),
                    State = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ConfirmedEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastError = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderIntakes", x => x.OrderId);
                    table.CheckConstraint("CK_OrderIntakes_Attempts", "[Attempts] >= 0");
                    table.CheckConstraint("CK_OrderIntakes_State", "[State] IN ('AwaitingSnapshot', 'Fulfilled', 'Closed', 'Rejected')");
                });

            migrationBuilder.CreateTable(
                name: "FulfillmentLines",
                columns: table => new
                {
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    FulfillmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Sku = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Options = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FulfillmentLines", x => new { x.FulfillmentId, x.LineNumber });
                    table.CheckConstraint("CK_FulfillmentLines_LineNumber", "[LineNumber] >= 1");
                    table.CheckConstraint("CK_FulfillmentLines_Options", "ISJSON([Options]) = 1");
                    table.CheckConstraint("CK_FulfillmentLines_Quantity", "[Quantity] >= 1 AND [Quantity] <= 99");
                    table.CheckConstraint("CK_FulfillmentLines_Text", "LEN([Sku]) > 0 AND LEN([Name]) > 0");
                    table.ForeignKey(
                        name: "FK_FulfillmentLines_Fulfillments_FulfillmentId",
                        column: x => x.FulfillmentId,
                        principalTable: "Fulfillments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FulfillmentTransitions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Action = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    FromStatus = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: true),
                    ToStatus = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ActorType = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ActorSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Detail = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    FulfillmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FulfillmentTransitions", x => x.Id);
                    table.CheckConstraint("CK_FulfillmentTransitions_Action", "[Action] IN ('Create', 'StartPreparation', 'MarkPacked', 'RegisterShipment', 'UpdateTracking', 'Dispatch', 'ConfirmDelivery', 'Close', 'FlagIntervention')");
                    table.CheckConstraint("CK_FulfillmentTransitions_Actor", "([ActorType] = 'Merchant' AND [ActorSubject] IS NOT NULL) OR ([ActorType] = 'System' AND [ActorSubject] IS NULL)");
                    table.CheckConstraint("CK_FulfillmentTransitions_ActorType", "[ActorType] IN ('Merchant', 'System')");
                    table.CheckConstraint("CK_FulfillmentTransitions_FromStatus", "[FromStatus] IS NULL OR [FromStatus] IN ('Pending', 'Preparing', 'Packed', 'Shipped', 'Delivered', 'Cancelled')");
                    table.CheckConstraint("CK_FulfillmentTransitions_ToStatus", "[ToStatus] IN ('Pending', 'Preparing', 'Packed', 'Shipped', 'Delivered', 'Cancelled')");
                    table.ForeignKey(
                        name: "FK_FulfillmentTransitions_Fulfillments_FulfillmentId",
                        column: x => x.FulfillmentId,
                        principalTable: "Fulfillments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Shipments",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProviderKind = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    CarrierName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    TrackingReference = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DispatchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FulfillmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Shipments", x => x.Id);
                    table.CheckConstraint("CK_Shipments_Carrier", "LEN([CarrierName]) >= 1 AND LEN([CarrierName]) <= 100");
                    table.CheckConstraint("CK_Shipments_ProviderKind", "[ProviderKind] IN ('Manual')");
                    table.CheckConstraint("CK_Shipments_Status", "[Status] IN ('Registered', 'Dispatched', 'Delivered')");
                    table.CheckConstraint("CK_Shipments_Timestamps", "([Status] = 'Registered' AND [DispatchedAt] IS NULL AND [DeliveredAt] IS NULL) OR ([Status] = 'Dispatched' AND [DispatchedAt] IS NOT NULL AND [DeliveredAt] IS NULL) OR ([Status] = 'Delivered' AND [DispatchedAt] IS NOT NULL AND [DeliveredAt] IS NOT NULL)");
                    table.CheckConstraint("CK_Shipments_Tracking", "[TrackingReference] IS NULL OR (LEN([TrackingReference]) >= 1 AND [TrackingReference] COLLATE Latin1_General_BIN2 NOT LIKE '%[^A-Za-z0-9-]%')");
                    table.ForeignKey(
                        name: "FK_Shipments_Fulfillments_FulfillmentId",
                        column: x => x.FulfillmentId,
                        principalTable: "Fulfillments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Fulfillments_TenantId_Status_CreatedAt",
                table: "Fulfillments",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_Fulfillments_OrderId",
                table: "Fulfillments",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentTransitions_FulfillmentId",
                table: "FulfillmentTransitions",
                column: "FulfillmentId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderIntakes_NextAttemptAt",
                table: "OrderIntakes",
                column: "NextAttemptAt",
                filter: "[State] = 'AwaitingSnapshot'");

            migrationBuilder.CreateIndex(
                name: "UX_Shipments_FulfillmentId",
                table: "Shipments",
                column: "FulfillmentId",
                unique: true);

            // Fulfillment lines are immutable copies (ADR-037 section 2), and the transition history is append-only
            // (section 3): no code path updates or deletes them, and the database refuses it too.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_FulfillmentLines_Immutable]
                ON [dbo].[FulfillmentLines]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 50401, N'Fulfillment lines are immutable.', 1;
                END
                """);
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_FulfillmentTransitions_AppendOnly]
                ON [dbo].[FulfillmentTransitions]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 50402, N'The fulfillment history is append-only.', 1;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down is a development rollback of an empty database only. Fulfillments, their history and the order
            // intakes (which hold the closure tombstones) are never discarded by a migration (ADR-037 section 9,
            // ADR-038 section 6): Down refuses instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [Fulfillments]) OR EXISTS (SELECT 1 FROM [OrderIntakes]) "
                + $"THROW {FulfillmentDataExistsError}, N'The Fulfillment database holds fulfillments or order intakes; they are never discarded by a migration.', 1;");

            migrationBuilder.DropTable(
                name: "FulfillmentLines");

            migrationBuilder.DropTable(
                name: "FulfillmentTransitions");

            migrationBuilder.DropTable(
                name: "OrderIntakes");

            migrationBuilder.DropTable(
                name: "Shipments");

            migrationBuilder.DropTable(
                name: "Fulfillments");
        }
    }
}
