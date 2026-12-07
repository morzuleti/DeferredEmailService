using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MiniValidation;
using Npgsql;
using static IndexModel;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDataProtection()
    .PersistKeysToDbContext<EmailDbContext>() 
    .SetApplicationName("DeferredEmailService");

builder.Services.AddRazorPages();

builder.Services.AddDbContext<EmailDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<EmailDbContext>();
    await db.Database.MigrateAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();

app.MapPost("/api/emails", async (EmailMessage email, EmailDbContext db) =>
{
    if (!MiniValidator.TryValidate(email, out var errors))
    {
        return Results.ValidationProblem(errors);
    }

    if (email.IdempotencyKey == Guid.Empty)
        return Results.BadRequest(new { error = "IdempotencyKey is required" });

    var existing = await db.Emails
        .AsNoTracking()
        .FirstOrDefaultAsync(e => e.IdempotencyKey == email.IdempotencyKey);

    if (existing != null)
        return Results.Ok(existing);  
    email.Status = "Pending";
    email.CreatedAt = DateTime.UtcNow;
    email.UpdatedAt = DateTime.UtcNow;

    db.Emails.Add(email);
    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException ex) when (IsUniqueViolation(ex))
    {
        return Results.Conflict(new { error = "Задача с таким ключом уже существует" });
    }

    return Results.Accepted(value:new { email.Id }); 
});

app.Run();

static bool IsUniqueViolation(DbUpdateException ex)
    => ex.InnerException is NpgsqlException { SqlState: "23505" };