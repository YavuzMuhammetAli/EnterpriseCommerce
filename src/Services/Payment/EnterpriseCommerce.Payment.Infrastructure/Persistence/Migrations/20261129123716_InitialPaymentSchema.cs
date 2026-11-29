using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Payment.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialPaymentSchema : Migration
    {
        /// <summary>The error Down raises instead of discarding payments, processed-event records or unpublished events.</summary>
        public const int PaymentDataExistsError = 50300;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrderClosures",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventType = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderClosures", x => x.OrderId);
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
                name: "Payments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderNumber = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false),
                    CustomerSubject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "char(3)", nullable: false),
                    PayBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaymentMethod = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    ClientId = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    RequestFingerprint = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    FailureReason = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    InterventionReason = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: true),
                    ResumeStatus = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    OrderOutcome = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    OrderOutcomeAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    StepStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LeaseOwner = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Version = table.Column<int>(type: "int", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Payments", x => x.Id);
                    table.CheckConstraint("CK_Payments_Amount", "[Amount] > 0 AND [Amount] <= 4950000000000");
                    table.CheckConstraint("CK_Payments_Attempts", "[Attempts] >= 0");
                    table.CheckConstraint("CK_Payments_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
                    table.CheckConstraint("CK_Payments_CustomerSubject", "LEN([CustomerSubject]) > 0");
                    table.CheckConstraint("CK_Payments_FailedHasReason", "[Status] <> 'Failed' OR [FailureReason] IS NOT NULL");
                    table.CheckConstraint("CK_Payments_FailureReason", "[FailureReason] IS NULL OR [FailureReason] IN ('Declined', 'PaymentWindowElapsed', 'OrderClosed')");
                    table.CheckConstraint("CK_Payments_Fingerprint", "DATALENGTH([RequestFingerprint]) = 32");
                    table.CheckConstraint("CK_Payments_Intervention", "([Status] = 'RequiresIntervention' AND [InterventionReason] IS NOT NULL AND [ResumeStatus] IN ('Processing', 'Unresolved', 'RefundPending')) OR ([Status] <> 'RequiresIntervention' AND [InterventionReason] IS NULL AND [ResumeStatus] IS NULL)");
                    table.CheckConstraint("CK_Payments_InterventionReason", "[InterventionReason] IS NULL OR [InterventionReason] IN ('ReconciliationTimedOut', 'RefundFailed', 'ProviderContractViolation')");
                    table.CheckConstraint("CK_Payments_OrderNumber", "[OrderNumber] LIKE 'EC-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'");
                    table.CheckConstraint("CK_Payments_OrderOutcome", "[OrderOutcome] IN ('Pending', 'Confirmed', 'Closed')");
                    table.CheckConstraint("CK_Payments_PaymentMethod", "LEN([PaymentMethod]) > 0 AND [PaymentMethod] NOT LIKE '%[^a-z0-9-]%'");
                    table.CheckConstraint("CK_Payments_ReasonMatchesStatus", "[FailureReason] IS NULL OR [Status] = 'Failed'");
                    table.CheckConstraint("CK_Payments_Status", "[Status] IN ('Initiated', 'Processing', 'Unresolved', 'Succeeded', 'Failed', 'RefundPending', 'Refunded', 'RequiresIntervention')");
                    table.CheckConstraint("CK_Payments_Terminal", "[Status] NOT IN ('Failed', 'Refunded') OR ([CompletedAt] IS NOT NULL AND [NextAttemptAt] IS NULL)");
                    table.CheckConstraint("CK_Payments_Version", "[Version] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "ProcessedEvents",
                columns: table => new
                {
                    Consumer = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventType = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false),
                    EventVersion = table.Column<int>(type: "int", nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcessedEvents", x => new { x.Consumer, x.EventId });
                    table.CheckConstraint("CK_ProcessedEvents_EventVersion", "[EventVersion] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "PaymentTransitions",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    FromStatus = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: true),
                    ToStatus = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: true),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    CausationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentTransitions", x => new { x.PaymentId, x.Version });
                    table.CheckConstraint("CK_PaymentTransitions_FromStatus", "[FromStatus] IS NULL OR [FromStatus] IN ('Initiated', 'Processing', 'Unresolved', 'Succeeded', 'Failed', 'RefundPending', 'Refunded', 'RequiresIntervention')");
                    table.CheckConstraint("CK_PaymentTransitions_Metadata", "LEN([CorrelationId]) > 0 AND LEN([CausationId]) > 0");
                    table.CheckConstraint("CK_PaymentTransitions_ToStatus", "[ToStatus] IN ('Initiated', 'Processing', 'Unresolved', 'Succeeded', 'Failed', 'RefundPending', 'Refunded', 'RequiresIntervention')");
                    table.ForeignKey(
                        name: "FK_PaymentTransitions_Payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "Payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProviderOperations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(120)", unicode: false, maxLength: 120, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "char(3)", nullable: false),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    ProviderReference = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                    FailureCode = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: true),
                    SendCount = table.Column<int>(type: "int", nullable: false),
                    QueryCount = table.Column<int>(type: "int", nullable: false),
                    LastSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastQueriedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderOperations", x => x.Id);
                    table.CheckConstraint("CK_ProviderOperations_Amount", "[Amount] > 0 AND [Amount] <= 4950000000000");
                    table.CheckConstraint("CK_ProviderOperations_Counts", "[SendCount] >= 0 AND [QueryCount] >= 0");
                    table.CheckConstraint("CK_ProviderOperations_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
                    table.CheckConstraint("CK_ProviderOperations_Kind", "[Kind] IN ('Charge', 'Refund')");
                    table.CheckConstraint("CK_ProviderOperations_Sequence", "[Sequence] >= 1 AND ([Kind] <> 'Charge' OR [Sequence] = 1)");
                    table.CheckConstraint("CK_ProviderOperations_Status", "[Status] IN ('Created', 'InFlight', 'Pending', 'Succeeded', 'Failed', 'Abandoned')");
                    table.CheckConstraint("CK_ProviderOperations_Succeeded", "[Status] <> 'Succeeded' OR ([ProviderReference] IS NOT NULL AND [CompletedAt] IS NOT NULL AND [SendCount] >= 1)");
                    table.ForeignKey(
                        name: "FK_ProviderOperations_Payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "Payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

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

            migrationBuilder.CreateIndex(
                name: "IX_Payments_NextAttemptAt",
                table: "Payments",
                column: "NextAttemptAt",
                filter: "[NextAttemptAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_Status",
                table: "Payments",
                columns: new[] { "Status", "OrderOutcome" });

            migrationBuilder.CreateIndex(
                name: "UX_Payments_ClientId_IdempotencyKey",
                table: "Payments",
                columns: new[] { "ClientId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Payments_OrderId",
                table: "Payments",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessedEvents_Consumer_ProcessedAt",
                table: "ProcessedEvents",
                columns: new[] { "Consumer", "ProcessedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_ProviderOperations_IdempotencyKey",
                table: "ProviderOperations",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_ProviderOperations_PaymentId_Kind_Sequence",
                table: "ProviderOperations",
                columns: new[] { "PaymentId", "Kind", "Sequence" },
                unique: true);

            // The transition history is append-only (ADR-034 section 5): no code path updates or deletes it, and the
            // database refuses it too.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_PaymentTransitions_AppendOnly]
                ON [dbo].[PaymentTransitions]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 50301, N'The payment transition history is append-only.', 1;
                END
                """);

            // The simulated provider's ledger (ADR-034 section 4): the books an external provider would keep, in its own
            // schema, read and written only by the simulated provider on its own connections. Not part of the EF model.
            migrationBuilder.Sql("CREATE SCHEMA [simulator];");
            migrationBuilder.Sql(
                """
                CREATE TABLE [simulator].[Operations] (
                    [IdempotencyKey] varchar(120) NOT NULL CONSTRAINT [PK_SimulatorOperations] PRIMARY KEY,
                    [Kind] varchar(8) NOT NULL CONSTRAINT [CK_SimulatorOperations_Kind] CHECK ([Kind] IN ('Charge', 'Refund')),
                    [Scenario] varchar(64) NOT NULL,
                    [Amount] decimal(19, 2) NOT NULL CONSTRAINT [CK_SimulatorOperations_Amount] CHECK ([Amount] > 0),
                    [Currency] char(3) NOT NULL,
                    [ChargeKey] varchar(120) NULL,
                    [Accepted] bit NOT NULL,
                    [Result] varchar(16) NULL CONSTRAINT [CK_SimulatorOperations_Result] CHECK ([Result] IS NULL OR [Result] IN ('Succeeded', 'Declined', 'Failed')),
                    [Code] varchar(40) NULL,
                    [Reference] varchar(100) NULL,
                    [ResultVisibleAt] datetimeoffset NOT NULL,
                    [CallCount] int NOT NULL CONSTRAINT [CK_SimulatorOperations_CallCount] CHECK ([CallCount] >= 1),
                    [CreatedAt] datetimeoffset NOT NULL,
                    [UpdatedAt] datetimeoffset NOT NULL,
                    CONSTRAINT [CK_SimulatorOperations_Accepted] CHECK ([Accepted] = 0 OR ([Result] IS NOT NULL AND [Reference] IS NOT NULL)),
                    CONSTRAINT [CK_SimulatorOperations_RefundCharge] CHECK ([Kind] <> 'Refund' OR [ChargeKey] IS NOT NULL)
                );
                CREATE INDEX [IX_SimulatorOperations_ChargeKey] ON [simulator].[Operations] ([ChargeKey]) WHERE [ChargeKey] IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down is a development rollback of an empty database only. Payments (money may have moved), their history,
            // processed-event records and committed but unpublished events are never discarded by a migration
            // (ADR-034 section 8, ADR-023 sections 5 and 7): Down refuses instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [Payments]) OR EXISTS (SELECT 1 FROM [ProcessedEvents]) OR EXISTS (SELECT 1 FROM [OrderClosures]) "
                + "OR EXISTS (SELECT 1 FROM [OutboxMessages] WHERE [PublishedAt] IS NULL) "
                + $"THROW {PaymentDataExistsError}, N'The Payment database holds payments, processed events or unpublished events; it is never rolled back by a migration.', 1;");
            migrationBuilder.Sql("DROP TABLE [simulator].[Operations];");
            migrationBuilder.Sql("DROP SCHEMA [simulator];");

            migrationBuilder.DropTable(
                name: "OrderClosures");

            migrationBuilder.DropTable(
                name: "OutboxMessages");

            migrationBuilder.DropTable(
                name: "PaymentTransitions");

            migrationBuilder.DropTable(
                name: "ProcessedEvents");

            migrationBuilder.DropTable(
                name: "ProviderOperations");

            migrationBuilder.DropTable(
                name: "Payments");
        }
    }
}
