using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SolarWin.Data.Migrations;

/// <summary>
/// Adds integer <c>LastActivityUnixMs</c> to <c>chat_rooms</c>, backfills existing rows from
/// ISO-8601 <c>LastActivity</c> text, and replaces <c>IX_chat_rooms_list</c> with a partial
/// covering order index <c>IX_chat_rooms_list_unix</c> (<c>WHERE DeletedAt IS NULL</c>) so active
/// room list queries avoid <c>julianday()</c> and temporary B-tree sorting.
/// </summary>
[DbContext(typeof(SolarWinDbContext))]
[Migration("20270101000200_AddChatRoomsLastActivityUnixMsIndex")]
public sealed class AddChatRoomsLastActivityUnixMsIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "LastActivityUnixMs",
            table: "chat_rooms",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.Sql("""
            UPDATE chat_rooms
            SET LastActivityUnixMs = CASE
                    WHEN LastActivity IS NOT NULL
                         AND julianday(LastActivity) IS NOT NULL
                         AND LastActivity NOT LIKE '0001-01-01%'
                    THEN CAST(ROUND((julianday(LastActivity) - 2440587.5) * 86400000.0) AS INTEGER)
                    ELSE 0
                END
            WHERE LastActivityUnixMs = 0;
            """);

        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_chat_rooms_list;");

        migrationBuilder.CreateIndex(
            name: "IX_chat_rooms_list_unix",
            table: "chat_rooms",
            columns: new[] { "Pinned", "LastActivityUnixMs", "RoomId" },
            descending: new[] { true, true, false },
            filter: "DeletedAt IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_chat_rooms_list_unix",
            table: "chat_rooms");

        migrationBuilder.DropColumn(
            name: "LastActivityUnixMs",
            table: "chat_rooms");

        migrationBuilder.CreateIndex(
            name: "IX_chat_rooms_list",
            table: "chat_rooms",
            columns: new[] { "Pinned", "LastActivity" },
            descending: new[] { true, true });
    }
}
