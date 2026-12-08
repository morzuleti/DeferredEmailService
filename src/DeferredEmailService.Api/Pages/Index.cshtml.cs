using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;

public class IndexModel : PageModel
{
    private readonly EmailDbContext _db;
    public IndexModel(EmailDbContext db) => _db = db;

    [BindProperty]
    public EmailInput Input { get; set; } = new();

    public string? SuccessMessage { get; set; }

    public void OnGet()
    {
        Input.IdempotencyKey = Guid.NewGuid();   
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid) return Page();

        var existing = await _db.Emails
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.IdempotencyKey == Input.IdempotencyKey);

        if (existing != null)
        {
            SuccessMessage = $"Письмо для {existing.To} уже запланировано на {existing.ScheduledAt:g} UTC.";
            ModelState.Clear();
            Input = new EmailInput { IdempotencyKey = Guid.NewGuid() }; 
            return Page();
        }

        var email = new EmailMessage
        {
            To = Input.To,
            Subject = Input.Subject,
            Body = Input.Body,
            ScheduledAt = Input.ScheduledAt.ToUniversalTime(),
            AvailableAt = Input.ScheduledAt.ToUniversalTime(),
            Status = "Pending",
            IdempotencyKey = Input.IdempotencyKey,
        };

        _db.Emails.Add(email);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            var raced = await _db.Emails
                .AsNoTracking()
                .FirstAsync(e => e.IdempotencyKey == Input.IdempotencyKey);

            SuccessMessage = $"Письмо для {raced.To} уже запланировано на {raced.ScheduledAt:g} UTC.";
            ModelState.Clear();
            Input = new EmailInput { IdempotencyKey = Guid.NewGuid() };
            return Page();
        }

        SuccessMessage = $"Письмо для {email.To} запланировано на {email.ScheduledAt:g} UTC.";
        ModelState.Clear();
        Input = new EmailInput() { IdempotencyKey = Guid.NewGuid() };
        return Page();
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    => ex.InnerException is Npgsql.PostgresException { SqlState: "23505" };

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
        [Required]
        public Guid IdempotencyKey { get; set; }   
    }
}