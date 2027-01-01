using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SolarWin.Data.Migrations;

/// <summary>
/// Splits ~11 KB message wire JSON out of <c>chat_messages</c> into cold <c>chat_message_payloads</c>,
/// adds pre-extracted hot columns (<c>CreatedAtUnixMs</c>, <c>EffectiveTimeUnixMs</c>,
/// <c>SenderAccountId</c>, <c>SenderDisplayName</c>, <c>PayloadHash</c>), and replaces expression
/// <c>julianday(...)</c> indexes with integer B-Tree indexes.
/// </summary>
[DbContext(typeof(SolarWinDbContext))]
[Migration("20270101000100_SplitChatMessagePayloadsAndUnixTimeIndexes")]
public sealed class SplitChatMessagePayloadsAndUnixTimeIndexes : Migration
{
    public const string CreatePayloadCleanupTriggerSql = """
        CREATE TRIGGER IF NOT EXISTS chat_messages_payload_ad AFTER DELETE ON chat_messages
        BEGIN
            DELETE FROM chat_message_payloads WHERE RowId = old.RowId;
        END;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "CreatedAtUnixMs",
            table: "chat_messages",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "EffectiveTimeUnixMs",
            table: "chat_messages",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<string>(
            name: "SenderAccountId",
            table: "chat_messages",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SenderDisplayName",
            table: "chat_messages",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PayloadHash",
            table: "chat_messages",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.CreateTable(
            name: "chat_message_payloads",
            columns: table => new
            {
                RowId = table.Column<Guid>(type: "TEXT", nullable: false),
                PayloadJson = table.Column<string>(type: "TEXT", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_chat_message_payloads", x => x.RowId);
                table.ForeignKey(
                    name: "FK_chat_message_payloads_chat_messages_RowId",
                    column: x => x.RowId,
                    principalTable: "chat_messages",
                    principalColumn: "RowId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql(CreatePayloadCleanupTriggerSql);

        // Backfill hot scalar columns & migrate non-retraction PayloadJson into cold sidecar table.
        migrationBuilder.Sql("""
            INSERT OR REPLACE INTO chat_message_payloads (RowId, PayloadJson)
            SELECT RowId, PayloadJson
            FROM chat_messages
            WHERE PayloadJson IS NOT NULL
              AND (Type IS NULL OR Type != 'messages.delete');

            UPDATE chat_messages
            SET CreatedAtUnixMs = CASE
                    WHEN CreatedAt IS NOT NULL AND julianday(CreatedAt) IS NOT NULL
                    THEN CAST(ROUND((julianday(CreatedAt) - 2440587.5) * 86400000.0) AS INTEGER)
                    ELSE NULL
                END,
                EffectiveTimeUnixMs = COALESCE(
                    CASE
                        WHEN COALESCE(CreatedAt, SyncedAt) IS NOT NULL AND julianday(COALESCE(CreatedAt, SyncedAt)) IS NOT NULL
                        THEN CAST(ROUND((julianday(COALESCE(CreatedAt, SyncedAt)) - 2440587.5) * 86400000.0) AS INTEGER)
                        ELSE 0
                    END,
                    0),
                SenderAccountId = CASE
                    WHEN PayloadJson IS NOT NULL THEN lower(NULLIF(COALESCE(
                        json_extract(PayloadJson, '$.sender.account_id'),
                        json_extract(PayloadJson, '$.sender.account.id'),
                        ''), ''))
                    ELSE NULL
                END,
                SenderDisplayName = CASE
                    WHEN PayloadJson IS NOT NULL THEN NULLIF(COALESCE(
                        NULLIF(json_extract(PayloadJson, '$.sender.nick'), ''),
                        NULLIF(json_extract(PayloadJson, '$.sender.username'), ''),
                        NULLIF(json_extract(PayloadJson, '$.sender.account.nick'), ''),
                        NULLIF(json_extract(PayloadJson, '$.sender.account.name'), ''),
                        NULLIF(json_extract(PayloadJson, '$.sender.account.username'), ''),
                        ''), '')
                    ELSE NULL
                END,
                PayloadJson = CASE
                    WHEN Type = 'messages.delete' THEN PayloadJson
                    ELSE NULL
                END;
            """);

        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_messages_room_created;");
        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_chat_messages_AnalyticsRoomTime;");
        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_chat_messages_AnalyticsTime;");
        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_messages_global_age;");

        migrationBuilder.CreateIndex(
            name: "IX_messages_analytics_room_time",
            table: "chat_messages",
            columns: ["RoomId", "Type", "CreatedAtUnixMs"]);

        migrationBuilder.CreateIndex(
            name: "IX_messages_analytics_time",
            table: "chat_messages",
            columns: ["Type", "CreatedAtUnixMs"]);

        migrationBuilder.CreateIndex(
            name: "IX_messages_effective_time",
            table: "chat_messages",
            column: "EffectiveTimeUnixMs");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_messages_effective_time", table: "chat_messages");
        migrationBuilder.DropIndex(name: "IX_messages_analytics_time", table: "chat_messages");
        migrationBuilder.DropIndex(name: "IX_messages_analytics_room_time", table: "chat_messages");

        migrationBuilder.Sql("""
            UPDATE chat_messages
            SET PayloadJson = COALESCE(
                PayloadJson,
                (SELECT p.PayloadJson FROM chat_message_payloads AS p WHERE p.RowId = chat_messages.RowId));
            DROP TRIGGER IF EXISTS chat_messages_payload_ad;
            """);

        migrationBuilder.DropTable(name: "chat_message_payloads");

        migrationBuilder.DropColumn(name: "PayloadHash", table: "chat_messages");
        migrationBuilder.DropColumn(name: "SenderDisplayName", table: "chat_messages");
        migrationBuilder.DropColumn(name: "SenderAccountId", table: "chat_messages");
        migrationBuilder.DropColumn(name: "EffectiveTimeUnixMs", table: "chat_messages");
        migrationBuilder.DropColumn(name: "CreatedAtUnixMs", table: "chat_messages");

        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS IX_chat_messages_AnalyticsTime ON chat_messages (julianday(CreatedAt));");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS IX_chat_messages_AnalyticsRoomTime ON chat_messages (RoomId, julianday(CreatedAt));");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS IX_messages_global_age ON chat_messages (julianday(COALESCE(CreatedAt, SyncedAt)));");
    }
}
