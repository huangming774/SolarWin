using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SolarWin.Data.Migrations;

[DbContext(typeof(SolarWinDbContext))]
[Migration("20261206000100_AddChatAnalyticsTimeIndexes")]
public sealed class AddChatAnalyticsTimeIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE INDEX IX_chat_messages_AnalyticsTime ON chat_messages (julianday(CreatedAt));");
        migrationBuilder.Sql("CREATE INDEX IX_chat_messages_AnalyticsRoomTime ON chat_messages (RoomId, julianday(CreatedAt));");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX IX_chat_messages_AnalyticsRoomTime;");
        migrationBuilder.Sql("DROP INDEX IX_chat_messages_AnalyticsTime;");
    }
}
