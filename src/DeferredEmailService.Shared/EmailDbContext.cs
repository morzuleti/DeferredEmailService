using DeferredEmailService.Shared.Models;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace DeferredEmailService.Shared.Data;

public class EmailDbContext : DbContext, IDataProtectionKeyContext
{
    public EmailDbContext(DbContextOptions<EmailDbContext> options) : base(options) { }

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<EmailMessage> Emails => Set<EmailMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EmailMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasConversion<string>();
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.HasIndex(e => e.IdempotencyKey).IsUnique();

            entity.HasIndex(e => e.AvailableAt)
                .HasDatabaseName("IX_Emails_Pending_Available")
                .HasFilter("\"Status\" = 'Pending'");

            entity.HasIndex(e => e.LockedUntil)
                .HasDatabaseName("IX_Emails_Sending_LockedUntil")
                .HasFilter("\"Status\" = 'Sending'");
        });
    }
}