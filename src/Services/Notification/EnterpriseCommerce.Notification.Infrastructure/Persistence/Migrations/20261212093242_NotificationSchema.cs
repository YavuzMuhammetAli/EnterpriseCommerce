using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NotificationSchema : Migration
    {
        /// <summary>Raised by <see cref="Down"/> while notifications, preferences or their audit exist.</summary>
        public const int NotificationDataExistsError = 50403;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NotificationPreferences",
                columns: table => new
                {
                    Subject = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Category = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationPreferences", x => new { x.Subject, x.Category });
                    table.CheckConstraint("CK_NotificationPreferences_Category", "[Category] IN ('MerchantOrderActivity')");
                });

            migrationBuilder.CreateTable(
                name: "Notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Category = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    RecipientRole = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "varchar(200)", unicode: false, maxLength: 200, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RequestFingerprint = table.Column<string>(type: "char(64)", nullable: true),
                    SourceEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    CausationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RecipientSubject = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true, collation: "Latin1_General_100_BIN2"),
                    TemplateData = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    TemplateVersion = table.Column<int>(type: "int", nullable: false),
                    Culture = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: false),
                    Status = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    SendBudgetStart = table.Column<int>(type: "int", nullable: false),
                    Deferrals = table.Column<int>(type: "int", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LeaseOwner = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastErrorCode = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    ProviderMessageId = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Notifications", x => x.Id);
                    table.CheckConstraint("CK_Notifications_Attempts", "[Attempts] >= 0");
                    table.CheckConstraint("CK_Notifications_Category", "[Category] IN ('Security', 'OrderUpdates', 'MerchantOrderActivity')");
                    table.CheckConstraint("CK_Notifications_Deferrals", "[Deferrals] >= 0");
                    table.CheckConstraint("CK_Notifications_Kind", "[Kind] IN ('account-confirmation', 'password-reset', 'order-confirmed', 'merchant-order-received', 'order-expired', 'payment-declined', 'shipment-dispatched', 'order-delivered', 'fulfillment-cancelled')");
                    table.CheckConstraint("CK_Notifications_LastErrorCode", "[LastErrorCode] IS NULL OR [LastErrorCode] NOT LIKE '%[^a-z0-9-]%' COLLATE Latin1_General_100_BIN2");
                    table.CheckConstraint("CK_Notifications_Lease", "([Status] = 'Processing' AND [LeaseOwner] IS NOT NULL AND [LeaseUntil] IS NOT NULL) OR ([Status] <> 'Processing' AND [LeaseOwner] IS NULL AND [LeaseUntil] IS NULL)");
                    table.CheckConstraint("CK_Notifications_RecipientRole", "[RecipientRole] IN ('Customer', 'MerchantMember', 'AccountHolder')");
                    table.CheckConstraint("CK_Notifications_SecurityShape", "[Category] <> 'Security' OR ([TenantId] IS NULL AND [OrderId] IS NULL AND [RecipientSubject] IS NULL)");
                    table.CheckConstraint("CK_Notifications_SendBudgetStart", "[SendBudgetStart] >= 0 AND [SendBudgetStart] <= [Attempts]");
                    table.CheckConstraint("CK_Notifications_SentAt", "([Status] = 'Sent' AND [SentAt] IS NOT NULL) OR ([Status] <> 'Sent' AND [SentAt] IS NULL)");
                    table.CheckConstraint("CK_Notifications_Status", "[Status] IN ('Pending', 'Processing', 'RetryScheduled', 'Sent', 'Failed', 'Suppressed', 'RequiresIntervention')");
                    table.CheckConstraint("CK_Notifications_TemplateData", "ISJSON([TemplateData]) = 1");
                    table.CheckConstraint("CK_Notifications_TemplateVersion", "[TemplateVersion] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "PreferenceChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Subject = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Category = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    OldValue = table.Column<bool>(type: "bit", nullable: false),
                    NewValue = table.Column<bool>(type: "bit", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CorrelationId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PreferenceChanges", x => new { x.Subject, x.Id });
                    table.CheckConstraint("CK_PreferenceChanges_Category", "[Category] IN ('MerchantOrderActivity')");
                    table.CheckConstraint("CK_PreferenceChanges_Changed", "[OldValue] <> [NewValue]");
                });

            migrationBuilder.CreateTable(
                name: "DeliveryAttempts",
                columns: table => new
                {
                    NotificationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Outcome = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false),
                    ErrorCode = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    DurationMs = table.Column<int>(type: "int", nullable: true),
                    ProviderMessageId = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeliveryAttempts", x => new { x.NotificationId, x.Number });
                    table.CheckConstraint("CK_DeliveryAttempts_Completion", "([Outcome] = 'InFlight' AND [CompletedAt] IS NULL) OR ([Outcome] <> 'InFlight' AND [CompletedAt] IS NOT NULL)");
                    table.CheckConstraint("CK_DeliveryAttempts_DurationMs", "[DurationMs] IS NULL OR [DurationMs] >= 0");
                    table.CheckConstraint("CK_DeliveryAttempts_Number", "[Number] >= 1");
                    table.CheckConstraint("CK_DeliveryAttempts_Outcome", "[Outcome] IN ('InFlight', 'Accepted', 'Transient', 'Permanent', 'ConfigurationError', 'Ambiguous')");
                    table.ForeignKey(
                        name: "FK_DeliveryAttempts_Notifications_NotificationId",
                        column: x => x.NotificationId,
                        principalTable: "Notifications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProtectedContents",
                columns: table => new
                {
                    NotificationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "varbinary(4096)", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProtectedContents", x => x.NotificationId);
                    table.CheckConstraint("CK_ProtectedContents_Ciphertext", "DATALENGTH([Ciphertext]) BETWEEN 1 AND 4096");
                    table.ForeignKey(
                        name: "FK_ProtectedContents_Notifications_NotificationId",
                        column: x => x.NotificationId,
                        principalTable: "Notifications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_Intervention",
                table: "Notifications",
                column: "CreatedAt",
                filter: "[Status] = 'RequiresIntervention'");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_LeaseUntil",
                table: "Notifications",
                column: "LeaseUntil",
                filter: "[Status] = 'Processing'");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_NextAttemptAt",
                table: "Notifications",
                column: "NextAttemptAt",
                filter: "[Status] IN ('Pending', 'RetryScheduled')");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_RecipientSubject_CreatedAt",
                table: "Notifications",
                columns: new[] { "RecipientSubject", "CreatedAt", "Id" },
                descending: new[] { false, true, true },
                filter: "[RecipientSubject] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_Notifications_IdempotencyKey",
                table: "Notifications",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProtectedContents_ExpiresAt",
                table: "ProtectedContents",
                column: "ExpiresAt");

            // A delivery attempt is written InFlight and completed once; a completed one never changes, and none is deleted.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_DeliveryAttempts_AppendOnly]
                ON [dbo].[DeliveryAttempts]
                AFTER UPDATE, DELETE
                AS
                BEGIN
                    IF @@ROWCOUNT = 0 RETURN;
                    SET NOCOUNT ON;
                    IF NOT EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted WHERE [Outcome] <> 'InFlight')
                        THROW 50401, N'A completed delivery attempt is never changed or deleted.', 1;
                END
                """);
            migrationBuilder.Sql(
                """
                CREATE TRIGGER [dbo].[TR_PreferenceChanges_AppendOnly]
                ON [dbo].[PreferenceChanges]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    IF @@ROWCOUNT = 0 RETURN;
                    SET NOCOUNT ON;
                    THROW 50402, N'The preference audit is append-only.', 1;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down is a development rollback of an empty database only. Notifications and their attempts, preferences and the
            // preference audit are never discarded by a migration: Down refuses instead.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [Notifications]) OR EXISTS (SELECT 1 FROM [NotificationPreferences]) OR EXISTS (SELECT 1 FROM [PreferenceChanges]) "
                + $"THROW {NotificationDataExistsError}, N'The Notification database holds notifications or preferences; they are never discarded by a migration.', 1;");

            migrationBuilder.DropTable(
                name: "DeliveryAttempts");

            migrationBuilder.DropTable(
                name: "NotificationPreferences");

            migrationBuilder.DropTable(
                name: "PreferenceChanges");

            migrationBuilder.DropTable(
                name: "ProtectedContents");

            migrationBuilder.DropTable(
                name: "Notifications");
        }
    }
}
