using DeferredEmailService.Shared.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DeferredEmailService.Worker.Services;

public class SmtpEmailSender
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string _password;
    private readonly string _from;

    public SmtpEmailSender(IConfiguration config)
    {
        _host = config["Smtp:Host"] ?? "smtp.gmail.com";
        _port = config.GetValue("Smtp:Port", 587);
        _user = config["Smtp:User"] ?? throw new InvalidOperationException("Smtp:User is required");
        _password = config["Smtp:Password"] ?? throw new InvalidOperationException("Smtp:Password is required");
        _from = config["Smtp:From"] ?? _user;
    }

    public async Task SendAsync(EmailMessage email, CancellationToken ct)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(_from));
        message.To.Add(MailboxAddress.Parse(email.To));
        message.Subject = email.Subject;
        message.Body = new TextPart("plain") { Text = email.Body };

        using var client = new SmtpClient();
        client.CheckCertificateRevocation = false;

        await client.ConnectAsync(_host, _port, SecureSocketOptions.StartTls, ct);
        await client.AuthenticateAsync(_user, _password, ct);
        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
    }
}