using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using Microsoft.EntityFrameworkCore;

namespace ShmsBackend.Api.Services.Payment;

public class ComplaintReminderSchedulerService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ComplaintReminderSchedulerService> _logger;
    private DateTime? _lastRunDate;

    public ComplaintReminderSchedulerService(
        IServiceProvider serviceProvider,
        ILogger<ComplaintReminderSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Complaint Reminder Scheduler Service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = ShmsBackend.Api.Utilities.Eat.Now;   // clock-time rule on Nairobi time

                // Run complaint overdue reminders daily at 13:00 Nairobi (10:00 UTC, as before)
                if (now.Hour == 13 && now.Minute >= 0 && now.Minute < 2
                    && _lastRunDate?.Date != now.Date)
                {
                    await RunComplaintReminders();
                    _lastRunDate = now.Date;
                }

                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Complaint Reminder Scheduler");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    /// <summary>Sends the overdue-complaint reminders. <paramref name="ignoreThresholds"/> skips the
    /// ReminderDays / 3-day-repeat filters (used by the SuperAdmin "run now" endpoint for testing).</summary>
    public async Task<int> RunComplaintReminders(bool ignoreThresholds = false)
    {
        _logger.LogInformation("Running complaint overdue reminders");
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();

        var now = DateTime.UtcNow;

        var allActiveComplaints = await context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => !c.IsDeleted && c.Status != "Closed")
            .ToListAsync();

        var complaints = allActiveComplaints.Where(c => ignoreThresholds ||
            ((now - c.CreatedAt).Days >= c.ComplaintType.ReminderDays &&
            (c.LastReminderSentAt == null || (now - c.LastReminderSentAt.Value).Days >= 3))
        ).ToList();

        if (!complaints.Any())
        {
            _logger.LogInformation("No overdue complaints require reminders");
            return 0;
        }

        // Fetch management users once before the loop
        var superAdmins = await context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var adminUsers = await context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var managers = await context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var secretaries = await context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
        var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();

        // Complaint has scalar TenantId/HouseId only (no Tenant/House nav properties — confirmed from
        // the entity), so tenant names and house numbers for the grouped-email rows are resolved via
        // bulk dictionary lookups, same pattern used elsewhere in this codebase for FK-only entities.
        var tenantIds = complaints.Select(c => c.TenantId).Distinct().ToList();
        var tenantNames = await context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var houseIds = complaints.Select(c => c.HouseId).Distinct().ToList();
        var houseNumbers = await context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        (string TicketNumber, string TenantName, string HouseNumber, int DaysOpen) ToItem(Complaint c) =>
            (c.TicketNumber, tenantNames.GetValueOrDefault(c.TenantId, "-"), houseNumbers.GetValueOrDefault(c.HouseId, "-"), (int)(now - c.CreatedAt).TotalDays);

        // Collapses a recipient's complaint list into one short in-app notification line — the
        // grouped-email templates render every row; a notification just needs enough to identify
        // what's overdue without duplicating the full template.
        static string BuildComplaintSummary(List<Complaint> items, int maxShown = 5)
        {
            var tickets = items.Select(c => c.TicketNumber).ToList();
            if (tickets.Count <= maxShown)
                return string.Join(", ", tickets);

            var shown = tickets.Take(maxShown);
            var remaining = tickets.Count - maxShown;
            return $"{string.Join(", ", shown)} +{remaining} more";
        }

        // LastReminderSentAt stamping stays per-complaint — notifications and emails are both now
        // grouped below (one message per recipient per run, not one per complaint per recipient).
        foreach (var complaint in complaints)
        {
            complaint.LastReminderSentAt = now;
        }

        // Management — one grouped email per management user, carrying the SAME full list every
        // time (matches prior behavior's scope: every management user already saw every complaint;
        // only the delivery is batched, not the audience).
        var allItems = complaints.Select(ToItem).ToList();
        foreach (var mgr in managementUsers)
        {
            try { await emailService.SendComplaintOverdueManagementGroupedEmailAsync(mgr.Email, mgr.FirstName, allItems, mgr.Id.ToString(), false); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }

            try
            {
                await notificationService.SendToUserAsync(
                    mgr.Id.ToString(),
                    $"{complaints.Count} complaint(s) require attention: {BuildComplaintSummary(complaints)}",
                    "property", "Complaint", null);
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint notification to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
        }

        // Agent — one grouped email per distinct escalated agent, containing only their own complaints.
        // Only work that is genuinely waiting on the agent: repairs not yet submitted (or sent back by the
        // tenant) and inspections that have no report yet. Work already submitted and awaiting the tenant's
        // verification is NOT the agent's to action.
        var overdueIds = complaints.Select(c => c.Id).ToList();
        var pendingInspections = await context.ComplaintInspections
            .Where(i => i.ReportedAt == null && overdueIds.Contains(i.ComplaintId))
            .Select(i => new { i.AgentId, i.ComplaintId }).ToListAsync();
        var agentWork = new Dictionary<Guid, List<Complaint>>();
        foreach (var c in complaints.Where(c => c.EscalatedToAgentId.HasValue
                     && (c.AgentCompletedAt == null || c.TenantVerificationStatus == "Rejected")))
        {
            if (!agentWork.TryGetValue(c.EscalatedToAgentId!.Value, out var l)) agentWork[c.EscalatedToAgentId.Value] = l = new List<Complaint>();
            l.Add(c);
        }
        foreach (var pi in pendingInspections)
        {
            var c = complaints.First(x => x.Id == pi.ComplaintId);
            if (!agentWork.TryGetValue(pi.AgentId, out var l)) agentWork[pi.AgentId] = l = new List<Complaint>();
            if (!l.Contains(c)) l.Add(c);
        }
        foreach (var group in agentWork)
        {
            var agent = await context.Agents.FirstOrDefaultAsync(a => a.Id == group.Key);
            if (agent == null) continue;
            var groupItems = group.Value;
            try { await emailService.SendComplaintOverdueAgentGroupedEmailAsync(agent.Email, agent.FirstName, groupItems.Select(ToItem).ToList(), agent.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint email to agent {Email}", ShmsBackend.Api.Common.LogMask.Email(agent.Email)); }

            try
            {
                await notificationService.SendToUserAsync(
                    agent.Id.ToString(),
                    $"{groupItems.Count} complaint(s) awaiting your work: {BuildComplaintSummary(groupItems)}",
                    "property", "Complaint", null);
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint notification to agent {Email}", ShmsBackend.Api.Common.LogMask.Email(agent.Email)); }
        }

        // Landlord — one grouped email per distinct landlord, for complaints billable to Management
        // awaiting their decision. Complaint already carries its own scalar LandlordId column
        // directly (confirmed from the entity), so it's used as-is — no House/Flat join needed.
        // Only tickets whose internal approval is finished and that are really waiting on the landlord's sign-off.
        var landlordGroups = complaints
            .Where(c => c.IsBillable == true && c.BillableTarget == "Management"
                        && c.CurrentApprovalStepOrder == null && c.LandlordDecision == null
                        && !c.NeedsResubmission && c.Status != "Closed")
            .GroupBy(c => c.LandlordId);
        foreach (var group in landlordGroups)
        {
            var landlord = await context.Landlords.FirstOrDefaultAsync(l => l.Id == group.Key);
            if (landlord == null) continue;
            var groupItems = group.ToList();
            try { await emailService.SendComplaintOverdueLandlordGroupedEmailAsync(landlord.Email, landlord.FirstName, groupItems.Select(ToItem).ToList(), landlord.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint email to landlord {Email}", ShmsBackend.Api.Common.LogMask.Email(landlord.Email)); }

            try
            {
                await notificationService.SendToUserAsync(
                    landlord.Id.ToString(),
                    $"{groupItems.Count} complaint(s) awaiting your decision: {BuildComplaintSummary(groupItems)}",
                    "property", "Complaint", null);
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send grouped overdue complaint notification to landlord {Email}", ShmsBackend.Api.Common.LogMask.Email(landlord.Email)); }
        }

        // Tenant — things only the tenant can move forward: a billed repair awaiting their decision, an
        // accepted charge still unpaid, or finished work waiting for their verification.
        var tenantGroups = complaints
            .Select(c => new
            {
                Complaint = c,
                Reason = ComplaintChargeHelper.IsTenantBilled(c) && c.Status == "Approved" && c.CurrentApprovalStepOrder == null && c.TenantChargeDecision == null
                            ? "needs your decision (fix through the system, or decline)"
                         : ComplaintChargeHelper.IsChargeOutstanding(c)
                            ? $"has a KES {c.BillableAmount:N0} charge waiting for payment"
                         : c.AgentCompletedAt != null && c.TenantVerificationStatus == null
                            ? "has completed work waiting for your verification"
                            : null
            })
            .Where(x => x.Reason != null)
            .GroupBy(x => x.Complaint.TenantId);
        foreach (var group in tenantGroups)
        {
            var lines = group.Select(x => $"{x.Complaint.TicketNumber} {x.Reason}").ToList();
            var summary = string.Join("; ", lines.Take(5)) + (lines.Count > 5 ? $" +{lines.Count - 5} more" : "");
            await ComplaintMail.ToTenantAsync(context, emailService, _logger, group.Key,
                group.First().Complaint.TicketNumber, "Complaint Reminder", $"Reminder: {summary}. Please open the portal to continue.");
            try { await notificationService.SendToUserAsync(group.Key.ToString(), $"Complaint reminder: {summary}", "property", "Complaint", null); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send complaint reminder notification to tenant"); }
        }

        await context.SaveChangesAsync();
        _logger.LogInformation("Sent grouped reminders for {Count} overdue complaints", complaints.Count);
        return complaints.Count;
    }
}
