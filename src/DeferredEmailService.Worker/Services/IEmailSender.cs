using DeferredEmailService.Shared.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace DeferredEmailService.Worker.Services
{
    public interface IEmailSender
    {
        Task SendAsync(EmailMessage email, CancellationToken ct);
    }
}
