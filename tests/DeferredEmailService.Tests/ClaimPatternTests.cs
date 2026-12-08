using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DeferredEmailService.Tests;

[Collection(PostgresCollection.Name)]
public class ClaimPatternTests
{
    private readonly PostgresFixture _fixture;

    public ClaimPatternTests(PostgresFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Claim_DoesNotPickFutureScheduledEmails()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        var future = new EmailMessage
        {
            To = "future@test.com",
            Subject = "s",
            Body = "b",
            IdempotencyKey = Guid.NewGuid(),
            ScheduledAt = DateTime.UtcNow.AddHours(1),
            AvailableAt = DateTime.UtcNow.AddHours(1),   // ← ключевое
            Status = "Pending"
        };
        db.Emails.Add(future);
        await db.SaveChangesAsync();

        var claimed = await ClaimBatchAsync(db, batchSize: 10);

        claimed.Should().BeEmpty("письмо запланировано на будущее");
    }

    [Fact]
    public async Task Claim_PicksDueEmails()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        var due = new EmailMessage
        {
            To = "due@test.com",
            Subject = "s",
            Body = "b",
            IdempotencyKey = Guid.NewGuid(),
            ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
            AvailableAt = DateTime.UtcNow.AddMinutes(-1),
            Status = "Pending"
        };
        db.Emails.Add(due);
        await db.SaveChangesAsync();

        var claimed = await ClaimBatchAsync(db, batchSize: 10);

        claimed.Should().HaveCount(1);
        claimed[0].Id.Should().Be(due.Id);
    }

    [Fact]
    public async Task Claim_SetsStatusToSendingAndLockedUntil()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        var due = await SeedDueEmailAsync(db);

        var before = DateTime.UtcNow;
        var claimed = await ClaimBatchAsync(db, batchSize: 10);
        var after = DateTime.UtcNow;

        claimed.Should().HaveCount(1);

        var reloaded = await db.Emails.AsNoTracking().FirstAsync(e => e.Id == due.Id);
        reloaded.Status.Should().Be("Sending");
        reloaded.LockedUntil.Should().NotBeNull();
        reloaded.LockedUntil!.Value.Should().BeOnOrAfter(before.AddMinutes(4.9));
        reloaded.LockedUntil!.Value.Should().BeOnOrBefore(after.AddMinutes(5.1));
    }

    [Fact]
    public async Task Claim_DoesNotPickAlreadyClaimedEmails()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        await SeedDueEmailAsync(db);

        var first = await ClaimBatchAsync(db, batchSize: 10);
        var second = await ClaimBatchAsync(db, batchSize: 10);

        first.Should().HaveCount(1);
        second.Should().BeEmpty("письмо уже в Sending с активным lease");
    }

    [Fact]
    public async Task Claim_RecoversExpiredLease()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        var stuck = new EmailMessage
        {
            To = "stuck@test.com",
            Subject = "s",
            Body = "b",
            IdempotencyKey = Guid.NewGuid(),
            ScheduledAt = DateTime.UtcNow.AddMinutes(-10),
            AvailableAt = DateTime.UtcNow.AddMinutes(-10),
            Status = "Sending",
            LockedUntil = DateTime.UtcNow.AddMinutes(-1)   // ← протух
        };
        db.Emails.Add(stuck);
        await db.SaveChangesAsync();

        // recovery — отдельный шаг, эмулируем его SQL
        var recovered = await db.Emails
            .Where(e => e.Status == "Sending" && e.LockedUntil != null && e.LockedUntil < DateTime.UtcNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, "Pending")
                .SetProperty(e => e.LockedUntil, (DateTime?)null));

        recovered.Should().Be(1);

        var claimed = await ClaimBatchAsync(db, batchSize: 10);
        claimed.Should().HaveCount(1);
    }

    [Fact]
    public async Task IdempotencyKey_UniqueConstraint_RejectsDuplicate()
    {
        await using var db = _fixture.CreateContext();
        await CleanupAsync(db);

        var key = Guid.NewGuid();
        db.Emails.Add(new EmailMessage
        {
            To = "a@test.com",
            Subject = "s",
            Body = "b",
            IdempotencyKey = key,
            ScheduledAt = DateTime.UtcNow,
            AvailableAt = DateTime.UtcNow,
            Status = "Pending"
        });
        await db.SaveChangesAsync();

        db.Emails.Add(new EmailMessage
        {
            To = "b@test.com",
            Subject = "s2",
            Body = "b2",
            IdempotencyKey = key,   // ← дубль
            ScheduledAt = DateTime.UtcNow,
            AvailableAt = DateTime.UtcNow,
            Status = "Pending"
        });

        var act = async () => await db.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();
    }

    // --- helpers ---

    private static async Task<EmailMessage> SeedDueEmailAsync(EmailDbContext db)
    {
        var email = new EmailMessage
        {
            To = "due@test.com",
            Subject = "s",
            Body = "b",
            IdempotencyKey = Guid.NewGuid(),
            ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
            AvailableAt = DateTime.UtcNow.AddMinutes(-1),
            Status = "Pending"
        };
        db.Emails.Add(email);
        await db.SaveChangesAsync();
        return email;
    }

    /// <summary>
    /// Копия ClaimBatchAsync из EmailWorker. В идеале вынести в общий static helper,
    /// чтобы тест не дублировал SQL. См. комментарий ниже.
    /// </summary>
    private static async Task<List<EmailMessage>> ClaimBatchAsync(EmailDbContext db, int batchSize)
    {
        var lockedUntil = DateTime.UtcNow.AddMinutes(5);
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
            .ToListAsync();

        if (claimedIds.Count == 0) return new List<EmailMessage>();

        return await db.Emails.AsNoTracking()
            .Where(e => claimedIds.Contains(e.Id))
            .ToListAsync();
    }

    private static async Task CleanupAsync(EmailDbContext db)
    {
        await db.Emails.ExecuteDeleteAsync();
    }
}