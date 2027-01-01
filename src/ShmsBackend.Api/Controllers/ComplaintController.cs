using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using System.Security.Claims;

namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ComplaintController : ControllerBase
{
    private readonly ShmsDbContext _context;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<ComplaintController> _logger;
    private readonly IMpesaService _mpesaService;

    public ComplaintController(
        ShmsDbContext context,
        IEmailService emailService,
        INotificationService notificationService,
        ILogger<ComplaintController> logger,
        IMpesaService mpesaService)
    {
        _mpesaService = mpesaService;
        _context = context;
        _emailService = emailService;
        _notificationService = notificationService;
        _logger = logger;
    }

    private Guid GetUserId()
    {
        var claim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    // GET /api/complaint/all
    // POST /api/complaint/run-reminders?force=true — SuperAdmin-only manual trigger of the daily overdue-complaint
    // reminders (management, agent, landlord and tenant). force=true ignores the ReminderDays / 3-day-repeat filters.
    [HttpPost("run-reminders")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> RunReminders([FromQuery] bool force, [FromServices] ComplaintReminderSchedulerService scheduler)
    {
        var count = await scheduler.RunComplaintReminders(force);
        return Ok(new { success = true, message = $"Reminders sent for {count} complaint(s).", data = new { count } });
    }

    [HttpGet("all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetAll(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? status = null,
        [FromQuery] Guid? complaintTypeId = null,
        [FromQuery] Guid? flatId = null,
        [FromQuery] Guid? houseId = null,
        [FromQuery] bool? isBillable = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? ticketNumberSearch = null,
        [FromQuery] string? search = null)
    {
        var query = _context.Complaints.AsQueryable();

        if (!string.IsNullOrEmpty(status))
            query = query.Where(c => c.Status == status);
        if (complaintTypeId.HasValue)
            query = query.Where(c => c.ComplaintTypeId == complaintTypeId.Value);
        if (flatId.HasValue)
            query = query.Where(c => c.FlatId == flatId.Value);
        if (houseId.HasValue)
            query = query.Where(c => c.HouseId == houseId.Value);
        if (isBillable.HasValue)
            query = query.Where(c => c.IsBillable == isBillable.Value);
        if (fromDate.HasValue)
            query = query.Where(c => c.CreatedAt >= fromDate.Value);
        if (toDate.HasValue)
            query = query.Where(c => c.CreatedAt <= toDate.Value.AddDays(1));
        if (!string.IsNullOrEmpty(ticketNumberSearch))
            query = query.Where(c => c.TicketNumber.Contains(ticketNumberSearch));

        // Free-text search — same reasoning as VacateController: Complaint has no Tenant/House/Flat/
        // ComplaintType navigation properties (only scalar Ids), so each match is a correlated Any(...)
        // subquery (EF translates this to an EXISTS semi-join). Kept independent of the existing narrow
        // `ticketNumberSearch` param above — this one is broader and also covers TicketNumber itself.
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            query = query.Where(c =>
                _context.Tenants.Any(t => t.Id == c.TenantId && (t.FirstName.Contains(s) || t.LastName.Contains(s) || t.Email.Contains(s))) ||
                _context.Houses.Any(h => h.Id == c.HouseId && h.HouseNumber.Contains(s)) ||
                _context.Flats.Any(f => f.Id == c.FlatId && f.FlatName.Contains(s)) ||
                _context.ComplaintTypes.Any(ct => ct.Id == c.ComplaintTypeId && ct.Name.Contains(s)) ||
                c.TicketNumber.Contains(s) ||
                c.Status.Contains(s));
        }

        var total = await query.CountAsync();

        var pagedComplaints = await query
            .OrderByDescending(c => c.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // Cross-table name lookups (in-memory projection after ToListAsync, matching PaymentController pattern)
        var complaintTypeIds = pagedComplaints.Select(c => c.ComplaintTypeId).Distinct().ToList();
        var complaintTypes = await _context.ComplaintTypes
            .Where(t => complaintTypeIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name);

        var houseIds = pagedComplaints.Select(c => c.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = pagedComplaints.Select(c => c.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantIds = pagedComplaints.Select(c => c.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.FirstName + " " + t.LastName);

        var complaintIds = pagedComplaints.Select(c => c.Id).ToList();
        var unreadCounts = await _context.ComplaintMessages
            .Where(m => complaintIds.Contains(m.ComplaintId) && m.SenderRole == "Tenant" && !m.IsReadByManagement)
            .GroupBy(m => m.ComplaintId)
            .Select(g => new { ComplaintId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.ComplaintId, g => g.Count);

        var data = pagedComplaints.Select(c => new
        {
            c.Id,
            c.TicketNumber,
            ComplaintTypeName = complaintTypes.GetValueOrDefault(c.ComplaintTypeId, "Unknown"),
            c.Status,
            c.IsBillable,
            c.BillableTarget,
            c.BillableAmount,
            HouseNumber = houses.GetValueOrDefault(c.HouseId, "-"),
            FlatName = flats.GetValueOrDefault(c.FlatId, "-"),
            TenantName = tenants.GetValueOrDefault(c.TenantId, "-"),
            c.CreatedAt,
            c.EscalatedAt,
            c.AgentCompletionNotes,
            c.TenantVerificationStatus,
            c.TenantRejectionReason,
            c.AgentRedoCount,
            UnreadMessageCount = unreadCounts.GetValueOrDefault(c.Id, 0)
        }).ToList();

        var totals = new
        {
            TotalOpen = await _context.Complaints.CountAsync(c => c.Status == "Open"),
            TotalBillable = await _context.Complaints.CountAsync(c => c.IsBillable == true),
            TotalClosed = await _context.Complaints.CountAsync(c => c.Status == "Closed")
        };

        return Ok(new
        {
            success = true,
            data,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)total / pageSize),
            totals
        });
    }

    // GET /api/complaint/{id}
    [HttpGet("{id}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetById(Guid id)
    {
        var complaint = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var result = await ComplaintDetailHelper.BuildAsync(_context, complaint, "Management");
        return Ok(new { success = true, data = result });
    }

    // PATCH /api/complaint/{id}/billable-decision
    [HttpPatch("{id}/billable-decision")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> BillableDecision(Guid id, [FromBody] BillableDecisionDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var adminId = GetUserId();

        if (complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "This complaint is closed. Reopen it before changing the billing decision." });
        if (complaint.CurrentApprovalStepOrder != null)
            return BadRequest(new { success = false, message = "The internal approval sequence is in progress — the billing decision can't be changed now." });
        if (complaint.EscalatedToAgentId != null || complaint.TenantChargePaidAt != null)
            return BadRequest(new { success = false, message = "This complaint has already been escalated or paid — the billing decision can no longer be changed." });
        if (complaint.Status == "Approved")
            return BadRequest(new { success = false, message = "This complaint is already approved. The billing decision can't be changed." });

        // A fresh billing decision wipes any earlier tenant fix-through-system choice.
        complaint.TenantChargeDecision = null;
        complaint.TenantChargeDecidedAt = null;
        complaint.TenantChargeDeclineReason = null;

        if (!dto.IsBillable)
        {
            if (string.IsNullOrWhiteSpace(dto.ResolutionNotes))
                return BadRequest(new { success = false, message = "Resolution notes are required when closing a complaint." });

            var originalStatus = complaint.Status;
            complaint.IsBillable = false;
            complaint.Status = "Closed";
            complaint.ReviewedAt = DateTime.UtcNow;
            complaint.ReviewedByAdminId = adminId;
            complaint.ClosedAt = DateTime.UtcNow;
            complaint.ClosedByAdminId = adminId;

            _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
            {
                Id = Guid.NewGuid(),
                ComplaintId = complaint.Id,
                FromStatus = originalStatus,
                ToStatus = "Closed",
                ChangedByAdminId = adminId,
                Notes = dto.ResolutionNotes,
                ChangedAt = DateTime.UtcNow
            });

            await _context.SaveChangesAsync();

            try
            {
                await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"Your complaint {complaint.TicketNumber} has been reviewed and closed: {dto.ResolutionNotes}", "property", "Complaint", complaint.Id.ToString());
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of complaint closure"); }

            try
            {
                var tenant2 = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == complaint.TenantId);
                if (tenant2 != null)
                    await _emailService.SendComplaintClosedEmailAsync(tenant2.Email, tenant2.FirstName, complaint.TicketNumber, dto.ResolutionNotes, tenant2.Id.ToString(), true);
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send complaint closure email"); }

            return Ok(new { success = true, message = "Complaint closed (not billable)." });
        }

        if (string.IsNullOrWhiteSpace(dto.Justification))
            return BadRequest(new { success = false, message = "Justification is required when marking a complaint billable." });

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == complaint.TenantId);
        var flat = await _context.Flats.FirstOrDefaultAsync(f => f.Id == complaint.FlatId);
        if (tenant == null || flat == null)
            return BadRequest(new { success = false, message = "Could not resolve tenant or flat for this complaint." });

        var initialPayment = await _context.Payments
            .Where(p => p.TenantId == tenant.Id && p.IsInitialPayment == true && p.TenancyCycle == tenant.TenancyCycle && !p.IsDeleted)
            .FirstOrDefaultAsync();

        bool withinGracePeriod = false;
        if (initialPayment?.PaidAt != null)
        {
            var nowEat = ShmsBackend.Api.Utilities.Eat.Now; var paidEat = ShmsBackend.Api.Utilities.Eat.From(initialPayment.PaidAt.Value);   // grace months counted on the Nairobi calendar
            var monthsSinceStart = ((nowEat.Year - paidEat.Year) * 12) + nowEat.Month - paidEat.Month;
            withinGracePeriod = monthsSinceStart < flat.BillableGracePeriodMonths;
        }

        if (dto.BillableTarget != "Tenant" && dto.BillableTarget != "Management")
            return BadRequest(new { success = false, message = "BillableTarget must be 'Tenant' or 'Management'." });

        string billableTarget;
        if (withinGracePeriod)
        {
            if (dto.BillableTarget == "Tenant")
                return BadRequest(new { success = false, message = "This tenant is within their protected grace period, so this can only be billed to the landlord." });
            billableTarget = "Management";
        }
        else
        {
            billableTarget = dto.BillableTarget;

            if (billableTarget == "Management" && string.IsNullOrWhiteSpace(dto.OverrideReason))
                return BadRequest(new { success = false, message = "An override reason is required when switching billable target to Management." });
        }

        if (billableTarget == "Management" && (dto.BillableAmount == null || dto.BillableAmount <= 0))
            return BadRequest(new { success = false, message = "A billable amount is required when the target is Management." });

        var firstStep = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Complaints")
            .OrderBy(s => s.StepOrder)
            .FirstOrDefaultAsync();

        if (firstStep == null)
            return BadRequest(new { success = false, errorCode = "NO_APPROVAL_SEQUENCE", message = "No approval sequence is configured for Complaints yet. Set one up under Setups > Approvals before proceeding." });

        complaint.IsBillable = true;
        complaint.BillableExplanation = dto.Justification;
        complaint.BillableAmount = dto.BillableAmount;
        complaint.BillableTarget = billableTarget;
        complaint.BillableTargetOverrideReason = dto.OverrideReason;
        complaint.Status = "UnderReview";
        complaint.ReviewedAt = DateTime.UtcNow;
        complaint.ReviewedByAdminId = adminId;
        complaint.CurrentApprovalStepOrder = firstStep.StepOrder;
        if (complaint.NeedsResubmission)
            complaint.ApprovalAttemptNumber = complaint.ApprovalAttemptNumber + 1;
        complaint.NeedsResubmission = false;
        complaint.LandlordDecision = null;
        complaint.LandlordDecisionNotes = null;
        complaint.FinalDecision = null;
        complaint.FinalDecisionAt = null;

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = "Open",
            ToStatus = "UnderReview",
            ChangedByAdminId = adminId,
            Notes = dto.Justification,
            ChangedAt = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToUserAsync(firstStep.ApproverId.ToString(), $"Complaint {complaint.TicketNumber} requires your approval (step 1).", "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify first approver"); }

        return Ok(new { success = true, message = "Complaint marked billable and sent for approval.", billableTarget });
    }

    // POST /api/complaint/{id}/reopen
    [HttpPost("{id}/reopen")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> Reopen(Guid id)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.Status != "Closed")
            return BadRequest(new { success = false, message = "This complaint is not closed." });

        var adminId = GetUserId();
        var declinedReopen = complaint.TenantChargeDecision == "Declined" && ComplaintChargeHelper.IsTenantBilled(complaint);
        var newStatus = declinedReopen ? "Approved" : (complaint.IsBillable == true ? "UnderReview" : "Open");
        if (declinedReopen)
        {
            complaint.TenantChargeDecision = null;
            complaint.TenantChargeDecidedAt = null;
            complaint.TenantChargeDeclineReason = null;
        }

        complaint.Status = newStatus;
        complaint.ClosedAt = null;
        complaint.ClosedByAdminId = null;

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = "Closed",
            ToStatus = newStatus,
            ChangedByAdminId = adminId,
            Notes = "Reopened.",
            ChangedAt = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"Your complaint {complaint.TicketNumber} has been reopened.", "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of complaint reopen"); }

        return Ok(new { success = true, message = "Complaint reopened.", newStatus });
    }

    // POST /api/complaint/{id}/inspect — send the flat's agent to assess damage BEFORE billing (no payment gate)
    [HttpPost("{id}/inspect")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> RequestInspection(Guid id, [FromBody] EscalateDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "This complaint is closed. Reopen it first." });
        if (complaint.EscalatedToAgentId != null)
            return BadRequest(new { success = false, message = "This complaint is already escalated for repair — inspection is no longer needed." });
        if (complaint.CurrentApprovalStepOrder != null || complaint.Status == "Approved")
            return BadRequest(new { success = false, message = "The billing decision is already in the approval process — an inspection can only be requested before billing is decided." });
        if (complaint.IsBillable == true && complaint.BillableTarget == "Management" && complaint.LandlordDecision == null
            && !complaint.NeedsResubmission)
            return BadRequest(new { success = false, message = "The billing decision is awaiting the landlord — an inspection can only be requested before billing is decided." });
        if (string.IsNullOrWhiteSpace(dto.Notes))
            return BadRequest(new { success = false, message = "Inspection instructions are required." });
        if (await _context.ComplaintInspections.AnyAsync(i => i.ComplaintId == id && i.ReportedAt == null))
            return BadRequest(new { success = false, message = "An inspection is already waiting for the agent's report." });

        var assignment = await _context.AgentFlats.Where(af => af.FlatId == complaint.FlatId)
            .OrderByDescending(af => af.AssignedAt).FirstOrDefaultAsync();
        if (assignment == null)
            return BadRequest(new { success = false, message = "No agent is assigned to this flat." });
        var agent = await _context.Agents.FirstOrDefaultAsync(a => a.Id == assignment.AgentId);
        if (agent == null)
            return BadRequest(new { success = false, message = "The agent assigned to this flat could not be found. Please reassign an agent first." });

        var round = (await _context.ComplaintInspections.Where(i => i.ComplaintId == id).MaxAsync(i => (int?)i.RoundNumber) ?? 0) + 1;
        var adminId = GetUserId();
        _context.ComplaintInspections.Add(new ComplaintInspection
        {
            ComplaintId = id,
            RoundNumber = round,
            AgentId = agent.Id,
            RequestedByAdminId = adminId,
            Instructions = dto.Notes.Trim(),
            RequestedAt = DateTime.UtcNow
        });
        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = id,
            FromStatus = complaint.Status,
            ToStatus = complaint.Status,
            ChangedByAdminId = adminId,
            Notes = $"Inspection #{round} requested (site visit to assess damage before billing). {dto.Notes.Trim()}",
            ChangedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        try { await _notificationService.SendToUserAsync(agent.Id.ToString(), $"Inspection requested for complaint {complaint.TicketNumber} — please assess the damage and submit a report.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of inspection"); }
        await ComplaintMail.ToAgentAsync(_context, _emailService, _logger, agent.Id, complaint.TicketNumber, "Inspection Requested",
            "Management has asked you to visit and inspect the reported damage so it can be billed accurately. This is an inspection only — no repair yet. Please submit your findings and photos through the agent portal.");

        try { await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"An agent will visit to inspect the issue on complaint {complaint.TicketNumber}. Please be available.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of inspection"); }
        await ComplaintMail.ToTenantAsync(_context, _emailService, _logger, complaint.TenantId, complaint.TicketNumber, "Inspection Visit Scheduled",
            "An agent has been asked to visit your house to inspect the reported issue. This is an assessment only. Please be available and give them access.");

        try { await _notificationService.SendToUserAsync(complaint.LandlordId.ToString(), $"An agent inspection has been requested for complaint {complaint.TicketNumber}.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify landlord of inspection"); }

        return Ok(new { success = true, message = $"Inspection requested from {agent.FirstName} {agent.LastName}." });
    }

    // POST /api/complaint/{id}/escalate
    [HttpPost("{id}/escalate")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> Escalate(Guid id, [FromBody] EscalateDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        var assignment = await _context.AgentFlats
            .Where(af => af.FlatId == complaint.FlatId)
            .OrderByDescending(af => af.AssignedAt)
            .FirstOrDefaultAsync();
        if (assignment == null)
            return BadRequest(new { success = false, message = "No agent is assigned to this flat." });

        var agent = await _context.Agents.FirstOrDefaultAsync(a => a.Id == assignment.AgentId);
        if (agent == null)
            return BadRequest(new { success = false, message = "The agent assigned to this flat could not be found. Please reassign an agent to this flat before escalating." });

        var adminId = GetUserId();

        // Not-billable tickets close straight away but may still be escalated for a physical fix (optional).
        var notBillableClosed = complaint.Status == "Closed" && complaint.IsBillable == false && complaint.EscalatedToAgentId == null;
        if (complaint.Status == "Closed" && !notBillableClosed)
            return BadRequest(new { success = false, message = "This complaint is closed. Reopen it first." });
        if (complaint.Status != "Approved" && !notBillableClosed)
            return BadRequest(new { success = false, message = $"This complaint cannot be escalated while its status is '{complaint.Status}'. It must be Approved first." });
        if (complaint.IsBillable == true && complaint.BillableTarget == "Management" && complaint.LandlordDecision != "Approved")
            return BadRequest(new { success = false, message = "Awaiting the landlord's approval before this can be escalated." });
        if (!ComplaintChargeHelper.ChargeSettledForEscalation(complaint))
            return BadRequest(new { success = false, message = complaint.TenantChargeDecision == null
                ? "The tenant has not yet chosen to fix this through the system."
                : complaint.TenantChargeDecision == "Declined"
                    ? "The tenant declined to fix this through the system."
                    : "The tenant's charge has not been paid yet. Wait for payment, or pay on the tenant's behalf." });
        if (complaint.EscalatedToAgentId != null && complaint.TenantVerificationStatus != "Rejected" && complaint.AgentCompletedAt == null)
            return BadRequest(new { success = false, message = "This complaint is already escalated to an agent." });
        if (string.IsNullOrWhiteSpace(dto.Notes))
            return BadRequest(new { success = false, message = "Escalation notes are required." });
        if (await _context.ComplaintInspections.AnyAsync(i => i.ComplaintId == id && i.ReportedAt == null))
            return BadRequest(new { success = false, message = "An inspection is still waiting for the agent's report. Wait for it before escalating for repair." });

        var statusBeforeEscalation = complaint.Status;
        if (notBillableClosed)
        {
            complaint.Status = "Approved";
            complaint.ClosedAt = null;
            complaint.ClosedByAdminId = null;
        }
        complaint.EscalatedToAgentId = assignment.AgentId;
        complaint.EscalatedAt = DateTime.UtcNow;
        complaint.EscalationNotes = dto.Notes;

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = statusBeforeEscalation,
            ToStatus = complaint.Status,
            ChangedByAdminId = adminId,
            Notes = $"Escalated to agent for physical resolution. {dto.Notes}",
            ChangedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        try { await _emailService.SendComplaintEscalatedAgentEmailAsync(agent.Email, agent.FirstName, complaint.TicketNumber, agent.Id.ToString(), true); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send agent escalation email"); }
        try { await _notificationService.SendToUserAsync(agent.Id.ToString(), $"Complaint {complaint.TicketNumber} has been escalated to you.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of escalation"); }

        return Ok(new { success = true, message = "Escalated to agent." });
    }

    // PATCH /api/complaint/{id}/final-close
    [HttpPatch("{id}/final-close")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> FinalClose(Guid id, [FromBody] FinalCloseDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "This complaint is already closed." });

        var canClose = complaint.TenantVerificationStatus == "Verified"
            || (complaint.EscalatedToAgentId == null
                && complaint.CurrentApprovalStepOrder == null
                && complaint.IsBillable == true
                && (complaint.BillableTarget == "Tenant"
                        ? (complaint.TenantChargeDecision == "Accepted" && (!ComplaintChargeHelper.HasChargeAmount(complaint) || complaint.TenantChargePaidAt != null))
                        : complaint.LandlordDecision != null));

        if (!canClose)
        {
            string closeBlockReason;
            if (complaint.CurrentApprovalStepOrder != null)
                closeBlockReason = "Cannot close — the internal approval sequence is still in progress.";
            else if (complaint.EscalatedToAgentId != null)
                closeBlockReason = "Cannot close — the complaint is escalated to an agent and the tenant has not verified the completed work.";
            else if (complaint.IsBillable == true && complaint.BillableTarget == "Tenant" && complaint.TenantChargeDecision != "Accepted")
                closeBlockReason = "Cannot close — the tenant has not yet chosen to fix this through the system (or decline).";
            else if (complaint.IsBillable == true && complaint.BillableTarget == "Tenant" && complaint.TenantChargePaidAt == null)
                closeBlockReason = "Cannot close — the tenant's charge has not been paid yet.";
            else if (complaint.IsBillable == true && complaint.BillableTarget == "Management" && complaint.LandlordDecision == null)
                closeBlockReason = "Cannot close — awaiting the landlord's final decision.";
            else
                closeBlockReason = "Cannot close — the complaint has not been fully resolved yet.";
            return BadRequest(new { success = false, message = closeBlockReason });
        }
        if (string.IsNullOrWhiteSpace(dto.ClosingComment))
            return BadRequest(new { success = false, message = "A closing comment is required." });

        var adminId = GetUserId();
        var originalStatus = complaint.Status;
        complaint.Status = "Closed";
        complaint.ClosedByAdminId = adminId;
        complaint.ClosedAt = DateTime.UtcNow;

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = originalStatus,
            ToStatus = "Closed",
            ChangedByAdminId = adminId,
            Notes = dto.ClosingComment,
            ChangedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == complaint.TenantId);
        if (tenant != null)
        {
            try { await _emailService.SendComplaintClosedEmailAsync(tenant.Email, tenant.FirstName, complaint.TicketNumber, dto.ClosingComment, tenant.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send final close email"); }
            try { await _notificationService.SendToUserAsync(tenant.Id.ToString(), $"Your complaint {complaint.TicketNumber} has been closed: {dto.ClosingComment}", "property", "Complaint", complaint.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of final close"); }
        }
        return Ok(new { success = true, message = "Complaint closed." });
    }

    // POST /api/complaint/{id}/charge/pay-on-behalf — management pays the tenant's complaint charge via STK push
    [HttpPost("{id}/charge/pay-on-behalf")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> PayChargeOnBehalf(Guid id, [FromBody] ComplaintChargePayDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.TenantChargeDecision == null && ComplaintChargeHelper.IsTenantBilled(complaint))
            return BadRequest(new { success = false, message = "The tenant has not yet chosen to fix this through the system." });

        var (attempt, error) = await ComplaintChargeHelper.StartAsync(_context, _mpesaService, complaint, dto.PhoneNumber, "Management", GetUserId());
        if (attempt == null) return BadRequest(new { success = false, stillConfirming = error == ComplaintChargeHelper.StillConfirmingMessage, message = error });
        return Ok(new { success = true, message = "Payment request sent. Ask the payer to check their phone.", data = new { checkoutRequestId = attempt.CheckoutRequestId, amount = attempt.Amount } });
    }

    // GET /api/complaint/charge/checkout-status/{checkoutRequestId}
    [HttpGet("charge/checkout-status/{checkoutRequestId}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetChargeCheckoutStatus(string checkoutRequestId)
    {
        var attempt = await _context.ComplaintCheckoutAttempts.Include(a => a.Complaint)
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);
        var now = DateTime.UtcNow;
        if (attempt == null)
            return Ok(new { success = true, data = new { attemptStatus = "Processing",
                outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View("Processing", null, now, now, null, forStaff: true) } });
        var outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View(attempt.AttemptStatus, attempt.ResultCode,
            attempt.CreatedAt, now, attempt.MpesaReceiptNumber, forStaff: true, resultDesc: attempt.ResultDesc);
        return Ok(new { success = true, data = new { attemptStatus = attempt.AttemptStatus, attempt.ResultDesc, paidAt = attempt.Complaint?.TenantChargePaidAt, outcome } });
    }

    // POST /api/complaint/charge/mark-timeout/{checkoutRequestId}
    [HttpPost("charge/mark-timeout/{checkoutRequestId}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> MarkChargeTimeout(string checkoutRequestId)
    {
        var attempt = await _context.ComplaintCheckoutAttempts.FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);
        if (attempt == null) return NotFound(new { success = false, message = "Checkout attempt not found." });
        if (attempt.ProcessedAt == null && attempt.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing)
        {
            // The screen stopped waiting. That is NOT a failure: M-Pesa has not answered and the payer may still have paid.
            attempt.AttemptStatus = ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed;
            attempt.ResultDesc = "Still confirming with M-Pesa (the screen stopped waiting)";
            await _context.SaveChangesAsync();
        }
        return Ok(new { success = true, attemptStatus = attempt.AttemptStatus });
    }

    // GET /api/complaint/charge-payments — management list of complaint charge payments (never exposed to landlords)
    [HttpGet("charge-payments")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetChargePayments(
        [FromQuery] string? state = null,   // Outstanding | Paid | AwaitingTenant | Declined
        [FromQuery] string? search = null,
        [FromQuery] Guid? flatId = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        var q = ShmsBackend.Api.Services.Reports.ComplaintChargeReportBuilder.ApplyFilters(_context,
            new ShmsBackend.Api.Services.Reports.ComplaintChargeFilters { State = state, Search = search, FlatId = flatId, FromDate = fromDate, ToDate = toDate });
        var total = await q.CountAsync();
        var totalPaid = await q.Where(c => c.TenantChargePaidAt != null).SumAsync(c => (decimal?)c.BillableAmount) ?? 0m;
        var totalOutstanding = await q.Where(c => c.TenantChargeDecision == "Accepted" && c.TenantChargePaidAt == null).SumAsync(c => (decimal?)c.BillableAmount) ?? 0m;
        var rows = await q.OrderByDescending(c => c.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new
            {
                c.Id, c.TicketNumber, c.Status, c.BillableAmount, c.BillableExplanation,
                c.TenantChargeDecision, c.TenantChargeDecidedAt, c.TenantChargeDeclineReason,
                c.TenantChargePaidAt, c.TenantChargeReceipt, c.TenantChargePaidBy, c.EscalatedToAgentId, c.CreatedAt,
                TenantName = _context.Tenants.Where(t => t.Id == c.TenantId).Select(t => t.FirstName + " " + t.LastName).FirstOrDefault(),
                TenantPhone = _context.Tenants.Where(t => t.Id == c.TenantId).Select(t => t.PhoneNumber).FirstOrDefault(),
                HouseNumber = _context.Houses.Where(h => h.Id == c.HouseId).Select(h => h.HouseNumber).FirstOrDefault(),
                FlatName = _context.Flats.Where(f => f.Id == c.FlatId).Select(f => f.FlatName).FirstOrDefault()
            }).ToListAsync();

        return Ok(new { success = true, data = rows, total, totalPaid, totalOutstanding, page, pageSize });
    }

    // PATCH /api/complaint/{id}/approval-action
    [HttpPatch("{id}/approval-action")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> ApprovalAction(Guid id, [FromBody] ApprovalActionDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        var adminId = GetUserId();
        var steps = await _context.ApprovalSequenceSteps.Where(s => s.Module == "Complaints").OrderBy(s => s.StepOrder).ToListAsync();
        var currentStep = steps.FirstOrDefault(s => s.StepOrder == complaint.CurrentApprovalStepOrder);

        if (currentStep == null)
            return BadRequest(new { success = false, message = "This complaint is not currently awaiting an internal approval step." });
        if (currentStep.ApproverId != adminId)
            return Forbid();
        _context.ComplaintApprovalActions.Add(new ComplaintApprovalAction
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            AttemptNumber = complaint.ApprovalAttemptNumber,
            StepOrder = currentStep.StepOrder,
            ApproverId = adminId,
            Decision = dto.Approved ? "Approved" : "Rejected",
            Notes = dto.Notes,
            ActionedAt = DateTime.UtcNow
        });
        if (!dto.Approved)
        {
            if (string.IsNullOrWhiteSpace(dto.Notes))
                return BadRequest(new { success = false, message = "Rejection notes are required." });

            complaint.CurrentApprovalStepOrder = null;
            complaint.NeedsResubmission = true;
            complaint.Status = "Rejected";
            await _context.SaveChangesAsync();

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                    $"Complaint {complaint.TicketNumber} was rejected at the approval step: {dto.Notes}. Resubmit the billable decision to restart.",
                    "property", "Complaint", complaint.Id.ToString());
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of approval rejection"); }

            try
            {
                var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
                foreach (var mgr in managementUsers)
                {
                    try { await _emailService.SendComplaintRejectedManagementEmailAsync(mgr.Email, mgr.FirstName, complaint.TicketNumber, dto.Notes, mgr.Id.ToString(), false); }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send rejection email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for complaint rejection email"); }

            return Ok(new { success = true, message = "Rejected. Management has been notified to resubmit." });
        }

        // Approved — advance to next step, or complete the sequence
        var nextStep = steps.FirstOrDefault(s => s.StepOrder > currentStep.StepOrder);
        await _context.SaveChangesAsync();

        if (nextStep != null)
        {
            complaint.CurrentApprovalStepOrder = nextStep.StepOrder;
            await _context.SaveChangesAsync();

            try { await _notificationService.SendToUserAsync(nextStep.ApproverId.ToString(), $"Complaint {complaint.TicketNumber} requires your approval (step {nextStep.StepOrder}).", "property", "Complaint", complaint.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify next approver"); }

            var nextApprover = await ApproverLookup.GetContactAsync(_context, nextStep.ApproverId);
            if (nextApprover != null)
            {
                try { await _emailService.SendApprovalStepEmailAsync(nextApprover.Email, nextApprover.FirstName, complaint.TicketNumber, nextStep.StepOrder, nextApprover.Id.ToString(), nextApprover.IsPortalUser); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send approval-step email"); }
            }

            return Ok(new { success = true, message = "Approved. Advanced to the next approval step." });
        }
        else
        {
            // Internal sequence fully cleared
            complaint.CurrentApprovalStepOrder = null;
            complaint.Status = "Approved";
            if (complaint.BillableTarget == "Tenant")
            {
                // Transparency-only for landlord — no action needed. The tenant now decides whether to fix it through the system.
                await _context.SaveChangesAsync();
                var billedTenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == complaint.TenantId);
                var amtText = ComplaintChargeHelper.HasChargeAmount(complaint) ? $" A charge of KES {complaint.BillableAmount!.Value:N2} applies." : "";
                try { await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"Complaint {complaint.TicketNumber} has been approved for a fix, billed to you.{amtText} Please open it to accept the fix through the system or decline.", "property", "Complaint", complaint.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of billed complaint"); }
                await ComplaintMail.ToTenantAsync(_context, _emailService, _logger, complaint.TenantId, complaint.TicketNumber, "Your Decision Is Needed",
                    $"Your complaint has been approved for a fix and is billed to you.{amtText} Please open it in your portal and choose to fix it through the system, or decline."); 
                return Ok(new { success = true, message = "Approved. Internal sequence complete — billed to tenant, no landlord action required." });
            }
            else
            {
                await _context.SaveChangesAsync();
                try { await _notificationService.SendToUserAsync(complaint.LandlordId.ToString(), $"Complaint {complaint.TicketNumber} requires your final approval.", "property", "Complaint", complaint.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify landlord of pending approval"); }
                var landlord = await _context.Landlords.FirstOrDefaultAsync(l => l.Id == complaint.LandlordId);
                if (landlord != null)
                {
                    try { await _emailService.SendLandlordApprovalNeededEmailAsync(landlord.Email, landlord.FirstName, complaint.TicketNumber, landlord.Id.ToString(), true); }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send landlord approval-needed email"); }
                }
                return Ok(new { success = true, message = "Approved. Internal sequence complete — sent to landlord for final approval." });
            }
        }
    }

    // GET /api/complaint/my-approval-queue
    [HttpGet("my-approval-queue")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetMyApprovalQueue()
    {
        var adminId = GetUserId();
        var myStepOrders = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Complaints" && s.ApproverId == adminId)
            .Select(s => s.StepOrder)
            .ToListAsync();

        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => c.CurrentApprovalStepOrder != null && myStepOrders.Contains(c.CurrentApprovalStepOrder.Value))
            .OrderBy(c => c.ReviewedAt)
            .ToListAsync();
        var data = new List<object>();
        foreach (var c in complaints)
            data.Add(await ComplaintDetailHelper.BuildAsync(_context, c, "Management"));

        return Ok(new { success = true, complaints = data });
    }

    // GET /api/complaint/my-approval-history
    [HttpGet("my-approval-history")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetMyApprovalHistory([FromQuery] int limit = 500)
    {
        var adminId = GetUserId();

        var actions = await _context.ComplaintApprovalActions
            .Where(a => a.ApproverId == adminId && (a.Decision == "Approved" || a.Decision == "Rejected"))
            .OrderByDescending(a => a.ActionedAt)
            .Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        var complaintIds = actions.Select(a => a.ComplaintId).Distinct().ToList();
        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => complaintIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c);

        var tenantIds = complaints.Values.Select(c => c.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var data = actions.Select(a =>
        {
            complaints.TryGetValue(a.ComplaintId, out var c);
            return new
            {
                a.Id,
                complaintId = a.ComplaintId,
                ticketNumber = c?.TicketNumber,
                complaintTypeName = c?.ComplaintType?.Name,
                tenantName = c != null && tenants.TryGetValue(c.TenantId, out var tn) ? tn : null,
                a.AttemptNumber,
                a.StepOrder,
                decision = a.Decision,
                notes = a.Notes,
                actionedAt = a.ActionedAt
            };
        }).ToList();

        return Ok(new { success = true, history = data });
    }

    // GET /api/complaint/{id}/messages
    [HttpGet("{id}/messages")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetMessages(Guid id)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        var messages = await _context.ComplaintMessages
            .Where(m => m.ComplaintId == id)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync();

        var unread = messages.Where(m => m.SenderRole == "Tenant" && !m.IsReadByManagement).ToList();
        foreach (var msg in unread)
            msg.IsReadByManagement = true;
        if (unread.Count > 0)
            await _context.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            messages = messages.Select(m => new
            {
                m.Id,
                m.SenderRole,
                m.SenderUserId,
                m.Message,
                m.CreatedAt,
                m.IsReadByManagement,
                m.IsReadByTenant
            })
        });
    }

    // POST /api/complaint/{id}/messages
    [HttpPost("{id}/messages")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> SendMessage(Guid id, [FromBody] ComplaintMessageDto dto)
    {
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        if (complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "This complaint is closed. Messaging is disabled." });

        if (string.IsNullOrWhiteSpace(dto.Message))
            return BadRequest(new { success = false, message = "Message cannot be empty." });

        var adminId = GetUserId();
        var message = new ComplaintMessage
        {
            ComplaintId = id,
            SenderRole = "Management",
            SenderUserId = adminId,
            Message = dto.Message,
            IsReadByManagement = true,
            IsReadByTenant = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.ComplaintMessages.Add(message);
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"New message on complaint {complaint.TicketNumber}: {dto.Message}", "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of new management message"); }

        return Ok(new
        {
            success = true,
            data = new
            {
                message.Id,
                message.SenderRole,
                message.SenderUserId,
                message.Message,
                message.CreatedAt,
                message.IsReadByManagement,
                message.IsReadByTenant
            }
        });
    }
}

public class BillableDecisionDto
{
    public bool IsBillable { get; set; }
    public string? Justification { get; set; }
    public string? BillableTarget { get; set; }
    [WholeShillings] public decimal? BillableAmount { get; set; }
    public string? OverrideReason { get; set; }
    public string? ResolutionNotes { get; set; }
}

public class EscalateDto
{
    public string? Notes { get; set; }
}

public class FinalCloseDto
{
    public string? ClosingComment { get; set; }
}

public class ApprovalActionDto { public bool Approved { get; set; } public string? Notes { get; set; } }

public class ComplaintMessageDto { public string Message { get; set; } = string.Empty; }

public class ComplaintChargePayDto
{
    public string PhoneNumber { get; set; } = string.Empty;
}
