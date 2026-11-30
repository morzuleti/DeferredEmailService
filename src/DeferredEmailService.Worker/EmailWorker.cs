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

            await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken);
        }
    }

    private async Task ProcessPendingEmailsAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        var emails = await db.Emails
            .Where(e => (e.Status == "Pending" || e.Status== "Failed") && e.ScheduledAt <= now )
            .OrderBy(e => e.ScheduledAt)
            .Take(10) 
            .ToListAsync(ct);

        if (emails.Count == 0) return;

        _logger.LogInformation("Найдено {Count} писем для отправки", emails.Count);

        var smtpHost = _config["Smtp:Host"] ?? "smtp.gmail.com";
        var smtpPort = _config.GetValue<int>("Smtp:Port", 587);
        var smtpUser = _config["Smtp:User"];
        var smtpPass = _config["Smtp:Password"];
        var fromAddress = _config["Smtp:From"] ?? smtpUser;

        foreach (var email in emails)
        {
            email.Status = "Sending";
            email.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            try
            {
                var message = new MimeMessage();
                message.From.Add(MailboxAddress.Parse(fromAddress));
                message.To.Add(MailboxAddress.Parse(email.To));
                message.Subject = email.Subject;
                message.Body = new TextPart("plain") { Text = email.Body };

                using var client = new SmtpClient();
                client.SslProtocols = System.Security.Authentication.SslProtocols.Tls12;
                await client.ConnectAsync(smtpHost, smtpPort, SecureSocketOptions.StartTls, ct);
                await client.AuthenticateAsync(smtpUser, smtpPass, ct);
                await client.SendAsync(message, ct);
                await client.DisconnectAsync(true, ct);

                email.Status = "Sent";
                email.ErrorMessage = null;
                _logger.LogInformation("Письмо ID={Id} для {To} успешно отправлено", email.Id, email.To);
            }
            catch (Exception ex)
            {
                email.Status = "Failed";
                email.ErrorMessage = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                _logger.LogError(ex, "Не удалось отправить письмо ID={Id} для {To}", email.Id, email.To);
            }

            email.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }
}