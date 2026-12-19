using Microsoft.EntityFrameworkCore;

namespace ToDoWizard.Server;

internal static class JournalMaintenance
{
    public static async Task RotateAfterRestoreAsync(ServerDb db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""UPDATE "Vaults" SET "Epoch" = gen_random_uuid()""");
        await db.Database.ExecuteSqlRawAsync("""UPDATE "Devices" SET "SessionId" = NULL WHERE "SessionId" IS NOT NULL""");
        await tx.CommitAsync();
    }
}
