using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace DeferredEmailService.Worker.Data;

public static class EmailClaimQuery
{
    public static async Task<List<EmailMessage>> ClaimBatchAsync(
        EmailDbContext db, int batchSize, TimeSpan lease, CancellationToken ct = default)
    {
        var lockedUntil = DateTime.UtcNow.Add(lease);

        var claimedIds = await db.Database
            .SqlQueryRaw<int>(@"
                UPDATE ""Emails"" SET
                    ""Status"" = 'Sending',
                    ""LockedUntil"" = {0},
                    ""UpdatedAt"" = now()
                WHERE ""Id"" IN (
                    SELECT ""Id"" FROM ""Emails""
                    WHERE ""Status"" = 'Pending'
                      AND ""AvailableAt"" <= now()
                    ORDER BY ""AvailableAt""
                    LIMIT {1}
                    FOR UPDATE SKIP LOCKED
                )
                RETURNING ""Id""",
                lockedUntil, batchSize)
            .ToListAsync(ct);

        if (claimedIds.Count == 0) return new List<EmailMessage>();

        return await db.Emails
            .AsNoTracking()
            .Where(e => claimedIds.Contains(e.Id))
            .ToListAsync(ct);
    }
}