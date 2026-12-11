using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialMessaging : Migration
    {
        /// <summary>Raised by <see cref="Down"/> while the processed-event records hold rows.</summary>
        public const int MessagingDataExistsError = 50400;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.CreateIndex(
                name: "IX_ProcessedEvents_Consumer_ProcessedAt",
                table: "ProcessedEvents",
                columns: new[] { "Consumer", "ProcessedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping processed-event records would let a replay apply their facts again (ADR-023 section 7): Down refuses
            // while any row exists.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [ProcessedEvents]) "
                + $"THROW {MessagingDataExistsError}, N'The Notification database holds processed-event rows; they are never discarded by a migration.', 1;");

            migrationBuilder.DropTable(
                name: "ProcessedEvents");
        }
    }
}
