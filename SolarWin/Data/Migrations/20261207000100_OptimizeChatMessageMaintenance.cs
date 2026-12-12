using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SolarWin.Data.Migrations;

[DbContext(typeof(SolarWinDbContext))]
[Migration("20261207000100_OptimizeChatMessageMaintenance")]
public sealed class OptimizeChatMessageMaintenance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Match the cutoff expression used by ChatWritePump.DeleteGlobalAgeSliceAsync.
        migrationBuilder.Sql("""
            CREATE INDEX IF NOT EXISTS IX_messages_global_age
            ON chat_messages (julianday(COALESCE(CreatedAt, SyncedAt)));
            """);
        migrationBuilder.Sql(ChatMessagesFtsDdl.DropUpdateTrigger);
        migrationBuilder.Sql(ChatMessagesFtsDdl.CreateUpdateTrigger);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(ChatMessagesFtsDdl.DropUpdateTrigger);
        migrationBuilder.Sql(ChatMessagesFtsDdl.LegacyCreateUpdateTrigger);
        migrationBuilder.Sql("DROP INDEX IF EXISTS IX_messages_global_age;");
    }
}
