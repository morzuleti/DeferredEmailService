using System.ComponentModel.DataAnnotations;

namespace DeferredEmailService.Shared.Models;

public class EmailMessage
{
    public int Id { get; set; }

    [Required]
    public Guid IdempotencyKey { get; set; }

    public int AttemptCount { get; set; } = 0;

    public const int MaxAttempts = 5;

    public DateTime AvailableAt { get; set; } = DateTime.UtcNow;

    public DateTime? LockedUntil { get; set; }

    [Required, EmailAddress, MaxLength(255)]
    public string To { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string Subject { get; set; } = string.Empty;

    [Required]
    public string Body { get; set; } = string.Empty;

    [Required]
    public DateTime ScheduledAt { get; set; }

    [Required, MaxLength(50)]
    public string Status { get; set; } = "Pending"; // Pending, Sending, Sent, Failed

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(1000)]
    public string? ErrorMessage { get; set; }
}