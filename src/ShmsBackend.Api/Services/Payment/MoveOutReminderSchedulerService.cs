using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Moving-out month reminders (step 3, Ronald, 2 Jan 2027). For every approved moving-out notice that is still open:
/// - on the 1st of the moving-out month: the tenant moves out this month and the inspection is open;
/// - 14 days before that month ends, while the inspection isn't submitted: the inspection is still to do.
/// Each goes once (MonthStartReminderAt / MonthEndReminderAt) to the assigned agent, Admin and Secretary, by bell
/// notification and email. Runs daily at 08:00 Nairobi time; a notice approved during its own month gets no start
/// reminder (the agent and approvers were told when it was approved).
/// </summary>
public class MoveOutReminderSchedulerService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<MoveOutReminderSchedulerService> _logger;
    private DateTime? _lastRunDate;

    public const int DaysBeforeMonthEnd = 14;

    public MoveOutReminderSchedulerService(IServiceProvider serviceProvider, ILogger<MoveOutReminderSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Move-out reminder scheduler started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = ShmsBackend.Api.Utilities.Eat.Now;
                if (now.Hour == 8 && now.Minute < 2 && _lastRunDate?.Date != now.Date)
                {
                    await RunAsync(null);
                    _lastRunDate = now.Date;
                }
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in move-out reminder scheduler");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Sends the reminders that are due on <paramref name="asOf"/> (a Nairobi date; today when null).
    /// Returns how many start and end reminders went out.
    /// </summary>
    public async Task<(int Start, int End)> RunAsync(DateTime? asOf)
    {
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();

        var today = (asOf ?? ShmsBackend.Api.Utilities.Eat.Today).Date;
        var todayIndex = today.Year * 12 + today.Month;
        var daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);

        var notices = await context.VacateRequests
            .Where(v => !v.IsDeleted && v.NoticeApprovedAt != null && v.ClosedAt == null
                && v.Status != "Cancelled" && v.Status != "Closed" && v.Status != "NoticeRejected"
                && v.VacateYear * 12 + v.VacateMonth == todayIndex
                && (v.MonthStartReminderAt == null || (v.MonthEndReminderAt == null && v.InspectionSubmittedAt == null && v.Status == "Open")))
            .ToListAsync();
        if (notices.Count == 0) return (0, 0);

        var houseIds = notices.Select(v => v.HouseId).Distinct().ToList();
        var houses = await context.Houses.Where(h => houseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HouseNumber);
        var flatIds = notices.Select(v => v.FlatId).Distinct().ToList();
        var flats = await context.Flats.Where(f => flatIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.FlatName);
        var tenantIds = notices.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await context.Tenants.IgnoreQueryFilters().Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");
        var agentIds = notices.Where(v => v.AssignedAgentId.HasValue).Select(v => v.AssignedAgentId!.Value).Distinct().ToList();
        var agents = await context.Agents.Where(a => agentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => new { a.Id, a.Email, a.FirstName });

        // Ronald: mainly Secretary and Admin.
        var admins = await context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var secretaries = await context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var management = admins.Concat(secretaries).ToList();

        int started = 0, ending = 0;
        foreach (var v in notices)
        {
            var monthLabel = VacateNoticeService.MonthLabel(v.VacateYear, v.VacateMonth);
            var house = houses.GetValueOrDefault(v.HouseId, "-");
            var flat = flats.GetValueOrDefault(v.FlatId, "-");
            var tenant = tenants.GetValueOrDefault(v.TenantId, "The tenant");
            var agent = v.AssignedAgentId.HasValue ? agents.GetValueOrDefault(v.AssignedAgentId.Value) : null;

            var kinds = new List<bool>();
            if (v.MonthStartReminderAt == null)
            {
                // Approved during its own moving-out month: everyone was told at approval, so no start reminder.
                var approvedInMonth = v.NoticeApprovedAt!.Value.AddHours(3) is var a && a.Year * 12 + a.Month == todayIndex;
                v.MonthStartReminderAt = DateTime.UtcNow;
                if (!approvedInMonth) { kinds.Add(false); started++; }
            }
            // Only while the inspection is still to do (Status Open, nothing submitted).
            if (v.MonthEndReminderAt == null && v.InspectionSubmittedAt == null && v.Status == "Open" && today.Day >= daysInMonth - DaysBeforeMonthEnd)
            {
                v.MonthEndReminderAt = DateTime.UtcNow;
                kinds.Add(true); ending++;
            }

            foreach (var monthEnd in kinds)
            {
                var text = monthEnd
                    ? $"{tenant} (house {house}, {flat}) moves out at the end of {monthLabel}, in {DaysBeforeMonthEnd} days. The moving-out inspection is still to do."
                    : $"{tenant} (house {house}, {flat}) moves out this month, {monthLabel}. The moving-out inspection is open.";

                if (agent != null)
                {
                    try { await notifications.SendToUserAsync(agent.Id.ToString(), text, "property", "Vacate", v.Id.ToString()); }
                    catch (Exception ex) { _logger.LogError(ex, "Move-out reminder notification to the agent failed"); }
                    try { await email.SendMoveOutReminderEmailAsync(agent.Email, agent.FirstName, tenant, house, flat, monthLabel, monthEnd, agent.Id.ToString(), true); }
                    catch (Exception ex) { _logger.LogError(ex, "Move-out reminder email to the agent failed"); }
                }
                try
                {
                    await notifications.SendToRolesAsync(new[] { NotificationAudience.Admin, NotificationAudience.Secretary },
                        text, "property", "Vacate", v.Id.ToString());
                }
                catch (Exception ex) { _logger.LogError(ex, "Move-out reminder notification to management failed"); }
                foreach (var m in management)
                {
                    try { await email.SendMoveOutReminderEmailAsync(m.Email, m.FirstName, tenant, house, flat, monthLabel, monthEnd, m.Id.ToString(), false); }
                    catch (Exception ex) { _logger.LogError(ex, "Move-out reminder email to management failed"); }
                }
            }
        }

        await context.SaveChangesAsync();
        _logger.LogInformation("Move-out reminders for {Date:yyyy-MM-dd}: {Start} start, {End} end", today, started, ending);
        return (started, ending);
    }
}
