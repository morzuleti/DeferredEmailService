using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace DeferredEmailService.Worker;

public class EmailWorker : BackgroundService
{
    private readonly ILogger<EmailWorker> _logger;
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly IConfiguration _config;

    public EmailWorker(
        ILogger<EmailWorker> logger,
        IDbContextFactory<EmailDbContext> dbFactory,
        IConfiguration config)
    {
        _logger = logger;
        _dbFactory = dbFactory;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _config.GetValue<int>("Worker:IntervalSeconds", 30);
        _logger.LogInformation("Email Worker запущен. Интервал опроса: {Interval} сек.", interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingEmailsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка при обработке писем");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ProcessPendingEmailsAsync(CancellationToken ct)
    {
        var emails = await ClaimBatchAsync(10, ct);

        if (emails.Count == 0) return;

        _logger.LogInformation("Найдено {Count} писем для отправки", emails.Count);
        using var client = new SmtpClient();
        var smtpPort = _config.GetValue<int>("Smtp:Port", 587);
        var smtpHost = _config["Smtp:Host"] ?? "smtp.gmail.com";
        var smtpUser = _config["Smtp:User"];
        var smtpPass = _config["Smtp:Password"];
      
        client.SslProtocols = System.Security.Authentication.SslProtocols.Tls12;
        try
        {
            await client.ConnectAsync(smtpHost, smtpPort, SecureSocketOptions.StartTls, ct);
            await client.AuthenticateAsync(smtpUser, smtpPass, ct);
            foreach (var email in emails)
            {
                await ProcessAsync(email, client, ct);
            }
        }
        catch (Exception)
        {

            throw;
        }
        finally
        {
            await client.DisconnectAsync(true, ct);
        }
    }

    public async Task SendAsync(EmailMessage email, SmtpClient client, CancellationToken ct)
    {
        var message = new MimeMessage();
        var fromAddress = _config["Smtp:From"] ?? _config["Smtp:User"];
        message.From.Add(MailboxAddress.Parse(fromAddress!));
        message.To.Add(MailboxAddress.Parse(email.To));
        message.Subject = email.Subject;
        message.Body = new TextPart("plain") { Text = email.Body };

        await client.SendAsync(message, ct);
    }

    public async Task<List<EmailMessage>> ClaimBatchAsync(int batchSize, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var claimed = await db.Emails
            .FromSql($"""
            SELECT * FROM Emails
            WHERE Status = 'Pending'
              AND AvailableAt <= now()
              AND (LockedUntil IS NULL OR LockedUntil < now())
              AND ScheduledAt <= now()
            ORDER BY ScheduledAt
            LIMIT {batchSize}
            FOR UPDATE SKIP LOCKED
            """)
            .ToListAsync(ct);

        foreach (var m in claimed)
        {
            m.Status = "Sending";
            m.LockedUntil = DateTime.UtcNow.AddMinutes(5);
            m.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return claimed;
    }

    private async Task ProcessAsync(EmailMessage message, SmtpClient client, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        try
        {
            await SendAsync(message, client, ct);
            message.Status = "Sent";
            message.ErrorMessage = null;
            message.LockedUntil = null;
            _logger.LogInformation("Письмо ID={Id} для {To} отправлено", message.Id, message.To);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            message.AttemptCount++;
            var reason = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;

            if (message.AttemptCount >= _config.GetValue<int>("Worker:MaxAttempts", 5))
            {
                message.Status = "Failed";
                message.ErrorMessage = reason;
                _logger.LogError(ex, "Письмо ID={Id} исчерпало попытки, перевод в Failed", message.Id);
            }
            else
            {
                message.Status = "Pending";
                message.AvailableAt = DateTime.UtcNow.AddMinutes(Math.Pow(2, message.AttemptCount));
                message.ErrorMessage = reason;
            }
            message.LockedUntil = null;
        }

        await db.SaveChangesAsync(ct);
    }
}