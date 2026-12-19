using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Data.Context;

namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Small helpers for complaint lifecycle emails (best-effort — never throw).
/// Once <see cref="UseBackground"/> has been called (at start-up), the mail is sent after the request has answered,
/// in a scope of its own: sending to every staff member one by one used to hold a tenant's tap for about 10 seconds.
/// The recipients are read when the mail is sent; nothing here ever touches money or the complaint itself.
/// </summary>
public static class ComplaintMail
{
    private static IServiceScopeFactory? _scopes;

    public static void UseBackground(IServiceScopeFactory scopes) => _scopes = scopes;

    public static Task ToManagementAsync(ShmsDbContext ctx, IEmailService email, ILogger logger, string ticket, string subject, string message)
        => Run(ctx, email, logger, (c, e, l) => SendToManagement(c, e, l, ticket, subject, message));

    public static Task ToTenantAsync(ShmsDbContext ctx, IEmailService email, ILogger logger, Guid tenantId, string ticket, string subject, string message)
        => Run(ctx, email, logger, (c, e, l) => SendToTenant(c, e, l, tenantId, ticket, subject, message));

    public static Task ToAgentAsync(ShmsDbContext ctx, IEmailService email, ILogger logger, Guid agentId, string ticket, string subject, string message)
        => Run(ctx, email, logger, (c, e, l) => SendToAgent(c, e, l, agentId, ticket, subject, message));

    /// <summary>In the background when start-up set it up; otherwise (tests, tools) inline as before.</summary>
    private static Task Run(ShmsDbContext ctx, IEmailService email, ILogger logger, Func<ShmsDbContext, IEmailService, ILogger, Task> send)
    {
        var scopes = _scopes;
        if (scopes == null) return send(ctx, email, logger);
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                var c = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
                var e = scope.ServiceProvider.GetRequiredService<IEmailService>();
                await send(c, e, logger);
            }
            catch (Exception ex) { logger.LogError(ex, "Background complaint email failed"); }
        });
        return Task.CompletedTask;
    }

    private static async Task SendToManagement(ShmsDbContext ctx, IEmailService email, ILogger logger, string ticket, string subject, string message)
    {
        try
        {
            var superAdmins = await ctx.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var admins = await ctx.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await ctx.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await ctx.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            foreach (var m in superAdmins.Concat(admins).Concat(managers).Concat(secretaries))
            {
                try { await email.SendComplaintUpdateEmailAsync(m.Email, m.FirstName, ticket, subject, message, m.Id.ToString(), false); }
                catch (Exception ex) { logger.LogError(ex, "Failed to send complaint update email to {Email}", m.Email); }
            }
        }
        catch (Exception ex) { logger.LogError(ex, "Failed to load management recipients for complaint email"); }
    }

    private static async Task SendToTenant(ShmsDbContext ctx, IEmailService email, ILogger logger, Guid tenantId, string ticket, string subject, string message)
    {
        try
        {
            var t = await ctx.Tenants.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tenantId);
            if (t != null) await email.SendComplaintUpdateEmailAsync(t.Email, t.FirstName, ticket, subject, message, t.Id.ToString(), true);
        }
        catch (Exception ex) { logger.LogError(ex, "Failed to send complaint update email to tenant"); }
    }

    private static async Task SendToAgent(ShmsDbContext ctx, IEmailService email, ILogger logger, Guid agentId, string ticket, string subject, string message)
    {
        try
        {
            var a = await ctx.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == agentId);
            if (a != null) await email.SendComplaintUpdateEmailAsync(a.Email, a.FirstName, ticket, subject, message, a.Id.ToString(), true);
        }
        catch (Exception ex) { logger.LogError(ex, "Failed to send complaint update email to agent"); }
    }
}
