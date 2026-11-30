using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.ComponentModel.DataAnnotations;

public class IndexModel : PageModel
{
    private readonly EmailDbContext _db;
    public IndexModel(EmailDbContext db) => _db = db;

    [BindProperty]
    public EmailInput Input { get; set; } = new();

    public string? SuccessMessage { get; set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid) return Page();

        var email = new EmailMessage
        {
            To = Input.To,
            Subject = Input.Subject,
            Body = Input.Body,
            ScheduledAt = Input.ScheduledAt.ToUniversalTime(), // Всегда храним в UTC
            Status = "Pending"
        };

        _db.Emails.Add(email);
        await _db.SaveChangesAsync();

        SuccessMessage = $"Письмо для {email.To} запланировано на {email.ScheduledAt:g} UTC.";
        ModelState.Clear();
        Input = new EmailInput();
        return Page();
    }

    public class EmailInput
    {
        [Required, EmailAddress]
        public string To { get; set; } = string.Empty;
        [Required]
        public string Subject { get; set; } = string.Empty;
        [Required]
        public string Body { get; set; } = string.Empty;
        [Required]
        public DateTime ScheduledAt { get; set; } = DateTime.Now.AddMinutes(5);
    }
}