using DeferredEmailService.Shared.Data;
using DeferredEmailService.Shared.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MiniValidation;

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

    email.Status = "Pending";
    email.CreatedAt = DateTime.UtcNow;
    email.UpdatedAt = DateTime.UtcNow;

    db.Emails.Add(email);
    await db.SaveChangesAsync();

    return Results.Created($"/api/emails/{email.Id}", email);
});

app.Run();