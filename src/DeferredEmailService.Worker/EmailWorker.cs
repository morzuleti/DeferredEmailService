using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using DeferredEmailService.Worker.Data;
using DeferredEmailService.Worker.Services;
using Microsoft.EntityFrameworkCore;

namespace DeferredEmailService.Worker;

public class EmailWorker : BackgroundService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    private readonly ILogger<EmailWorker> _logger;
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly SmtpEmailSender _sender;
    private readonly IConfiguration _config;

    public EmailWorker(
        ILogger<EmailWorker> logger,
        IDbContextFactory<EmailDbContext> dbFactory,
        IConfiguration config)
    {
        _logger = logger;
        _dbFactory = dbFactory;
        _config = config;
        _sender = new SmtpEmailSender(config);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var interval = _config.GetValue("Worker:IntervalSeconds", 30);
        var batchSize = _config.GetValue("Worker:BatchSize", 10);
        var recoveryEvery = _config.GetValue("Worker:RecoveryEveryCycles", 10);

        _logger.LogInformation(
            "EmailWorker started: interval={Interval}s, batch={Batch}, lease={Lease}m",
            interval, batchSize, LeaseDuration.TotalMinutes);

        var cycle = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (cycle % recoveryEvery == 0)
                    await RecoverStuckAsync(ct);

                var processed = await ProcessBatchAsync(batchSize, ct);
                if (processed == 0)
                    await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogInformation("EmailWorker shutting down gracefully");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Worker cycle failed");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            cycle++;
        }
    }

    private async Task<int> ProcessBatchAsync(int batchSize, CancellationToken ct)
    {
        var claimed = await ClaimBatchAsync(batchSize, ct);
        if (claimed.Count == 0) return 0;

        _logger.LogInformation("Claimed {Count} emails", claimed.Count);

        foreach (var email in claimed)
            await SendOneAsync(email, ct);

        return claimed.Count;
    }

    private async Task<List<EmailMessage>> ClaimBatchAsync(int batchSize, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await EmailClaimQuery.ClaimBatchAsync(db, batchSize, LeaseDuration, ct);
    }

    private async Task SendOneAsync(EmailMessage email, CancellationToken ct)
    {
        try
        {
            await _sender.SendAsync(email, ct);

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.Emails
                .Where(e => e.Id == email.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, "Sent")
                    .SetProperty(e => e.LockedUntil, (DateTime?)null)
                    .SetProperty(e => e.UpdatedAt, DateTime.UtcNow)
                    .SetProperty(e => e.ErrorMessage, (string?)null), ct);

            _logger.LogInformation("Email {Id} → {To} sent", email.Id, email.To);
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(email, ex, ct);
        }
    }

    private async Task HandleFailureAsync(EmailMessage email, Exception ex, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var decision = EmailRetryPolicy.Decide(email, now);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.Emails
            .Where(e => e.Id == email.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, decision.NextStatus)
                .SetProperty(e => e.AttemptCount, decision.NewAttemptCount)
                .SetProperty(e => e.AvailableAt, decision.NextAvailableAt)
                .SetProperty(e => e.LockedUntil, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, now)
                .SetProperty(e => e.ErrorMessage,
                    ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message), ct);

        if (decision.IsExhausted)
        {
            _logger.LogError(ex,
                "Email {Id} → {To} EXHAUSTED after {N} attempts → DeadLetter",
                email.Id, email.To, decision.NewAttemptCount);
        }
        else
        {
            var delaySeconds = (int)(decision.NextAvailableAt - now).TotalSeconds;
            _logger.LogWarning(ex,
                "Email {Id} → {To} failed (attempt {N}/{Max}), retry in {Delay}s",
                email.Id, email.To, decision.NewAttemptCount, EmailMessage.MaxAttempts, delaySeconds);
        }
    }

    private async Task RecoverStuckAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var recovered = await db.Emails
            .Where(e => e.Status == "Sending" && e.LockedUntil != null && e.LockedUntil < DateTime.UtcNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, "Pending")
                .SetProperty(e => e.LockedUntil, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow)
                .SetProperty(e => e.ErrorMessage, "Recovered from expired lease"), ct);

        if (recovered > 0)
            _logger.LogWarning("Recovered {Count} emails from expired lease", recovered);
    }
}