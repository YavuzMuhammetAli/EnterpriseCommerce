using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseCommerce.Order.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InboxProcessedEvents : Migration
    {
        /// <summary>The error Down raises instead of discarding processed-event records.</summary>
        public const int ProcessedEventsExistError = 50203;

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
            // Dropping the records would let a replay apply their facts again (ADR-023 section 7): Down refuses while any exists.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [ProcessedEvents]) "
                + $"THROW {ProcessedEventsExistError}, N'The Order database holds processed-event records; they are never discarded by a migration.', 1;");

            migrationBuilder.DropTable(
                name: "ProcessedEvents");
        }
    }
}
