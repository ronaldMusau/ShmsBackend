using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using System.IO;
using System.Security.Claims;

namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/portalcomplaint")]
public class PortalComplaintController : ControllerBase
{
    private readonly ShmsDbContext _context;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<PortalComplaintController> _logger;
    private readonly IMpesaService _mpesaService;

    public PortalComplaintController(
        ShmsDbContext context,
        IEmailService emailService,
        INotificationService notificationService,
        ILogger<PortalComplaintController> logger,
        IMpesaService mpesaService)
    {
        _mpesaService = mpesaService;
        _context = context;
        _emailService = emailService;
        _notificationService = notificationService;
        _logger = logger;
    }

    /// <summary>
    /// The signed-in tenant's complaints from their current tenancy only (1 Jan 2027). A tenant account can come back for a
    /// new tenancy (TenancyCycle goes up), and the requests, messages, charges and verifications of an earlier tenancy are
    /// not theirs to open or act on now; the list already worked this way. Staff and landlords keep the full history.
    /// </summary>
    private IQueryable<Complaint> CurrentTenancyOf(Guid tenantId) =>
        _context.Complaints.Where(c => c.TenantId == tenantId
            && _context.Tenants.Any(t => t.Id == tenantId && t.TenancyCycle == c.TenancyCycle));

    private Guid GetUserId()
    {
        var claim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    // POST /api/portalcomplaint
    [HttpPost]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> Create([FromBody] CreateComplaintDto dto)
    {
        var tenantId = GetUserId();
        if (tenantId == Guid.Empty)
            return Unauthorized(new { success = false, message = "Invalid token." });

        var tenant = await _context.Tenants
            .Include(t => t.House)
                .ThenInclude(h => h != null ? h.Flat : null)
            .FirstOrDefaultAsync(t => t.Id == tenantId);

        if (tenant?.House == null || tenant.House.Flat == null)
            return BadRequest(new { success = false, message = "You do not currently have an assigned house." });

        if (TenantAccessHelper.IsReadOnlyUntilMoveIn(tenant))
            return BadRequest(new { success = false, message = "Your account is read-only until your move-in month arrives." });

        var complaintType = await _context.ComplaintTypes.FirstOrDefaultAsync(t => t.Id == dto.ComplaintTypeId && t.IsActive);
        if (complaintType == null)
            return BadRequest(new { success = false, message = "Invalid complaint type." });

        dto.Description = (dto.Description ?? string.Empty).Trim();
        if (dto.Description.Length < 10)
            return BadRequest(new { success = false, message = "Please describe the problem in at least 10 characters." });
        if (dto.Description.Length > 2000)
            return BadRequest(new { success = false, message = "The description is too long (maximum 2000 characters)." });

        var ticketNumber = await TicketNumberHelper.GenerateAsync(_context, tenant.House.HouseNumber);

        var complaint = new Complaint
        {
            TicketNumber = ticketNumber,
            TenantId = tenantId,
            TenancyCycle = tenant.TenancyCycle,
            HouseId = tenant.House.Id,
            FlatId = tenant.House.Flat.Id,
            LandlordId = tenant.House.Flat.LandlordId,
            ComplaintTypeId = dto.ComplaintTypeId,
            Description = dto.Description,
            Status = "Open",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _context.Complaints.AddAsync(complaint);

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            ComplaintId = complaint.Id,
            FromStatus = null,
            ToStatus = "Open",
            ChangedByTenantId = tenantId,
            ChangedAt = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();

        // Tenant confirmation
        try
        {
            await _emailService.SendComplaintConfirmationEmailAsync(tenant.Email, tenant.FirstName, complaint.TicketNumber, complaintType.Name, tenant.Id.ToString(), true);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send tenant complaint confirmation email"); }

        try
        {
            await _notificationService.SendToUserAsync(tenantId.ToString(), $"Your complaint {complaint.TicketNumber} has been received.", "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send tenant complaint notification"); }

        // Management alert
        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();

            foreach (var mgr in managementUsers)
            {
                try
                {
                    await _emailService.SendComplaintManagementAlertEmailAsync(
                        mgr.Email, mgr.FirstName, complaint.TicketNumber, complaintType.Name,
                        $"{tenant.FirstName} {tenant.LastName}", tenant.House.HouseNumber, tenant.House.Flat.FlatName, mgr.Id.ToString(), false);
                }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send management complaint email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }

            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"New complaint {complaint.TicketNumber} raised by {tenant.FirstName} {tenant.LastName}.",
                "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to process management complaint alerts"); }

        // Landlord notification
        try
        {
            await _notificationService.SendToUserAsync(complaint.LandlordId.ToString(), $"A complaint has been raised at {tenant.House.HouseNumber} - {tenant.House.Flat.FlatName}.", "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send landlord complaint notification"); }

        return Ok(new { success = true, data = new { complaint.Id, complaint.TicketNumber, complaint.Status } });
    }

    // GET /api/portalcomplaint/my-complaints
    [HttpGet("my-complaints")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetMyComplaints([FromQuery] int limit = 500)
    {
        var tenantId = GetUserId();
        if (tenantId == Guid.Empty)
            return Unauthorized(new { success = false, message = "Invalid token." });

        var tenant = await _context.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant == null)
            return Unauthorized(new { success = false, message = "Invalid token." });

        // Tenant self-service view: scoped to the CURRENT tenancy cycle only, so a tenant revived
        // across multiple delete/re-register cycles doesn't see complaints filed about a different,
        // prior tenancy mixed into their current list. This filter is deliberately NOT applied to the
        // admin Complaints report/list (ComplaintReportBuilder / ComplaintController.GetAll), which must
        // keep showing full cross-cycle history for audit purposes. Do not copy this filter over there.
        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .Where(c => c.TenantId == tenantId && c.TenancyCycle == tenant.TenancyCycle)
            .OrderByDescending(c => c.CreatedAt)
            .Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        var complaintIds = complaints.Select(c => c.Id).ToList();
        // The visits on each ticket (number and the tenant's verdict only), so a list can tell a repair is waiting for the tenant.
        var attemptsByComplaint = (await _context.ComplaintWorkAttempts.AsNoTracking()
                .Where(w => complaintIds.Contains(w.ComplaintId))
                .Select(w => new { w.ComplaintId, w.AttemptNumber, w.TenantVerdict })
                .ToListAsync())
            .GroupBy(w => w.ComplaintId)
            .ToDictionary(g => g.Key, g => g.OrderBy(w => w.AttemptNumber).Select(w => new { attemptNumber = w.AttemptNumber, tenantVerdict = w.TenantVerdict }).ToList());
        var unreadCounts = await _context.ComplaintMessages
            .Where(m => complaintIds.Contains(m.ComplaintId) && m.SenderRole == "Management" && !m.IsReadByTenant)
            .GroupBy(m => m.ComplaintId)
            .Select(g => new { ComplaintId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.ComplaintId, g => g.Count);
        // The latest message on each ticket, for the app's Messages list (one row per conversation, newest first).
        var lastMessages = (await _context.ComplaintMessages.AsNoTracking()
                .Where(m => complaintIds.Contains(m.ComplaintId))
                .Select(m => new { m.ComplaintId, m.SenderRole, m.Message, m.CreatedAt })
                .ToListAsync())
            .GroupBy(m => m.ComplaintId)
            .ToDictionary(g => g.Key, g => new { Count = g.Count(), Last = g.OrderByDescending(m => m.CreatedAt).First() });

        var result = complaints.Select(c => new
        {
            id = c.Id,
            ticketNumber = c.TicketNumber,
            complaintTypeId = c.ComplaintTypeId,
            complaintTypeName = c.ComplaintType?.Name,
            description = c.Description,
            status = c.Status,
            isBillable = c.IsBillable,
            billableTarget = c.BillableTarget,
            // The status the tenant sees (Submitted, Your decision needed, Payment due, Awaiting fix...) is worked out from
            // these, the same as on the ticket itself; without them a reviewed or paid ticket showed the wrong status.
            billableAmount = c.BillableAmount,
            reviewedAt = c.ReviewedAt,
            tenantChargeDecision = c.TenantChargeDecision,
            tenantChargePaidAt = c.TenantChargePaidAt,
            workAttempts = attemptsByComplaint.GetValueOrDefault(c.Id),
            createdAt = c.CreatedAt,
            escalatedAt = c.EscalatedAt,
            closedAt = c.ClosedAt,
            agentCompletedAt = c.AgentCompletedAt,
            agentCompletionNotes = c.AgentCompletionNotes,
            tenantVerificationStatus = c.TenantVerificationStatus,
            attachments = c.Attachments.Select(a => new
            {
                a.FilePath,
                a.FileType,
                a.FileSizeBytes,
                a.UploadedAt
            }),
            unreadMessageCount = unreadCounts.GetValueOrDefault(c.Id, 0),
            messageCount = lastMessages.TryGetValue(c.Id, out var lm) ? lm.Count : 0,
            lastMessageAt = lm?.Last.CreatedAt,
            lastMessageFrom = lm?.Last.SenderRole,
            lastMessage = lm == null ? null : (lm.Last.Message.Length > 120 ? lm.Last.Message[..120] + "…" : lm.Last.Message)
        }).ToList();

        return Ok(new { success = true, complaints = result });
    }

    // GET /api/portalcomplaint/landlord/my-complaints
    [HttpGet("landlord/my-complaints")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordComplaints([FromQuery] int limit = 500)
    {
        var landlordIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(landlordIdStr, out var landlordId))
            return Unauthorized();

        // Main rows first, then all attachments for those complaints in ONE query. (A nested collection inside
        // this projection made the database do a correlated lookup per complaint and the page took ~25 s.)
        var rows = await (
            from c in _context.Complaints.AsNoTracking()
            join h in _context.Houses on c.HouseId equals h.Id
            join f in _context.Flats on h.FlatId equals f.Id
            join t in _context.Tenants on c.TenantId equals t.Id
            where c.LandlordId == landlordId
            orderby c.CreatedAt descending
            select new
            {
                id = c.Id,
                ticketNumber = c.TicketNumber,
                complaintTypeId = c.ComplaintTypeId,
                complaintTypeName = c.ComplaintType.Name,
                description = c.Description,
                status = c.Status,
                isBillable = c.IsBillable,
                billableTarget = c.BillableTarget,
                createdAt = c.CreatedAt,
                houseNumber = h.HouseNumber,
                flatId = f.Id,
                flatName = f.FlatName,
                tenantFirstName = t.FirstName,
                tenantLastName = t.LastName,
                escalatedAt = c.EscalatedAt,
                closedAt = c.ClosedAt,
                agentCompletionNotes = c.AgentCompletionNotes,
                tenantVerificationStatus = c.TenantVerificationStatus,
                tenantRejectionReason = c.TenantRejectionReason,
                agentRedoCount = c.AgentRedoCount
            }
        ).Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        var ids = rows.Select(r => r.id).ToList();
        var attachmentRows = ids.Count == 0
            ? new List<ComplaintAttachment>()
            : await _context.ComplaintAttachments.AsNoTracking().Where(a => ids.Contains(a.ComplaintId)).ToListAsync();
        var byComplaint = attachmentRows.ToLookup(a => a.ComplaintId);

        var complaints = rows.Select(r => new
        {
            r.id, r.ticketNumber, r.complaintTypeId, r.complaintTypeName, r.description, r.status, r.isBillable,
            r.billableTarget, r.createdAt, r.houseNumber, r.flatId, r.flatName, r.tenantFirstName, r.tenantLastName,
            r.escalatedAt, r.closedAt, r.agentCompletionNotes, r.tenantVerificationStatus, r.tenantRejectionReason,
            r.agentRedoCount,
            attachments = byComplaint[r.id].Select(a => new { a.FilePath, a.FileType, a.FileSizeBytes, a.UploadedAt }).ToList()
        }).ToList();

        return Ok(new { success = true, complaints });
    }

    // GET /api/portalcomplaint/landlord/{id}
    [HttpGet("landlord/{id}")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordComplaintDetail(Guid id)
    {
        var landlordId = GetUserId();
        var complaint = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == id && c.LandlordId == landlordId);

        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var result = await ComplaintDetailHelper.BuildAsync(_context, complaint, "Landlord");
        return Ok(new { success = true, data = result });
    }

    // GET /api/portalcomplaint/{id}
    [HttpGet("{id}")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetTenantComplaintDetail(Guid id)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId)
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found." });

        var result = await ComplaintDetailHelper.BuildAsync(_context, complaint, "Tenant");
        return Ok(new { success = true, data = result });
    }

    // GET /api/portalcomplaint/{id}/messages
    [HttpGet("{id}/messages")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetTenantMessages(Guid id)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        var messages = await _context.ComplaintMessages
            .Where(m => m.ComplaintId == id)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync();

        var unread = messages.Where(m => m.SenderRole == "Management" && !m.IsReadByTenant).ToList();
        foreach (var msg in unread)
            msg.IsReadByTenant = true;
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

    // POST /api/portalcomplaint/{id}/messages
    [HttpPost("{id}/messages")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> SendTenantMessage(Guid id, [FromBody] ComplaintMessageDto dto)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        if (complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "This complaint is closed. Messaging is disabled." });

        if (string.IsNullOrWhiteSpace(dto.Message))
            return BadRequest(new { success = false, message = "Message cannot be empty." });

        var message = new ComplaintMessage
        {
            ComplaintId = id,
            SenderRole = "Tenant",
            SenderUserId = tenantId,
            Message = dto.Message,
            IsReadByManagement = false,
            IsReadByTenant = true,
            CreatedAt = DateTime.UtcNow
        };

        _context.ComplaintMessages.Add(message);
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"New message from tenant on complaint {complaint.TicketNumber}: {dto.Message}",
                "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of new tenant message"); }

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

    // GET /api/portalcomplaint/agent/{id}
    [HttpGet("agent/{id}")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> GetAgentComplaintDetail(Guid id)
    {
        var agentId = GetUserId();
        var complaint = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == id && (c.EscalatedToAgentId == agentId
                || _context.ComplaintInspections.Any(i => i.ComplaintId == c.Id && i.AgentId == agentId)));

        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found or not assigned to you." });

        var result = await ComplaintDetailHelper.BuildAsync(_context, complaint, "Agent", agentId);
        return Ok(new { success = true, data = result });
    }

    // POST /api/portalcomplaint/{complaintId}/attachments
    [HttpPost("{complaintId}/attachments")]
    [Authorize(Roles = "Tenant")]
    [RequestSizeLimit(25_000_000)]
    public async Task<IActionResult> UploadAttachments(Guid complaintId, [FromForm] List<IFormFile> images, [FromForm] List<IFormFile> documents)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == complaintId);
        if (complaint == null)
            return NotFound(new { success = false, message = "Complaint not found." });

        images ??= new List<IFormFile>();
        documents ??= new List<IFormFile>();

        if (complaint.ReviewedAt != null || complaint.Status == "Closed")
            return BadRequest(new { success = false, message = "Attachments can only be added when the complaint is first raised." });
        var fileError = ComplaintFileRules.Validate(images, documents, 3);
        if (fileError != null) return BadRequest(new { success = false, message = fileError });
        var allFiles = images.Concat(documents).ToList();

        var saveDir = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "complaint-attachments");
        Directory.CreateDirectory(saveDir);

        var savedAttachments = new List<ComplaintAttachment>();
        foreach (var file in allFiles)
        {
            var ext = Path.GetExtension(file.FileName);
            var fileName = $"{Guid.NewGuid()}{ext}";
            var fullPath = Path.Combine(saveDir, fileName);
            using (var stream = new FileStream(fullPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }
            savedAttachments.Add(new ComplaintAttachment
            {
                Id = Guid.NewGuid(),
                ComplaintId = complaintId,
                FilePath = $"/complaint-attachments/{fileName}",
                FileType = images.Contains(file) ? "Image" : "Document",
                FileSizeBytes = file.Length,
                UploadedAt = DateTime.UtcNow
            });
        }

        _context.ComplaintAttachments.AddRange(savedAttachments);
        await _context.SaveChangesAsync();

        return Ok(new { success = true, attachmentCount = savedAttachments.Count });
    }

    // POST /api/portalcomplaint/{id}/inspection-evidence — agent uploads photos/documents for their open inspection
    [HttpPost("{id}/inspection-evidence")]
    [Authorize(Roles = "Agent")]
    [RequestSizeLimit(25_000_000)]
    public async Task<IActionResult> UploadInspectionEvidence(Guid id, [FromForm] List<IFormFile> images, [FromForm] List<IFormFile> documents)
    {
        var agentId = GetUserId();
        var inspection = await _context.ComplaintInspections
            .FirstOrDefaultAsync(i => i.ComplaintId == id && i.AgentId == agentId && i.ReportedAt == null);
        if (inspection == null) return NotFound(new { success = false, message = "No open inspection found for you on this complaint." });

        images ??= new List<IFormFile>();
        documents ??= new List<IFormFile>();
        var fileError = ComplaintFileRules.Validate(images, documents, 5);
        if (fileError != null) return BadRequest(new { success = false, message = fileError });

        var saveDir = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "complaint-attachments");
        Directory.CreateDirectory(saveDir);
        foreach (var (file, type) in images.Select(f => (f, "Image")).Concat(documents.Select(f => (f, "Document"))))
        {
            var fileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
            using (var stream = new FileStream(Path.Combine(saveDir, fileName), FileMode.Create))
                await file.CopyToAsync(stream);
            _context.ComplaintAttachments.Add(new ComplaintAttachment
            {
                Id = Guid.NewGuid(), ComplaintId = id, FilePath = $"/complaint-attachments/{fileName}",
                FileType = type, FileSizeBytes = file.Length, UploadedAt = DateTime.UtcNow,
                Stage = "Inspection", AttemptNumber = inspection.RoundNumber
            });
        }
        await _context.SaveChangesAsync();
        return Ok(new { success = true });
    }

    // PATCH /api/portalcomplaint/{id}/inspection-report — agent submits findings; management then sets the billable amount
    [HttpPatch("{id}/inspection-report")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> SubmitInspectionReport(Guid id, [FromBody] AgentCompleteDto dto)
    {
        var agentId = GetUserId();
        var inspection = await _context.ComplaintInspections
            .FirstOrDefaultAsync(i => i.ComplaintId == id && i.AgentId == agentId && i.ReportedAt == null);
        if (inspection == null) return NotFound(new { success = false, message = "No open inspection found for you on this complaint." });
        if (string.IsNullOrWhiteSpace(dto.Notes)) return BadRequest(new { success = false, message = "Inspection findings are required." });

        var complaint = await _context.Complaints.FirstAsync(c => c.Id == id);
        inspection.ReportNotes = dto.Notes.Trim();
        inspection.ReportedAt = DateTime.UtcNow;
        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(), ComplaintId = id, FromStatus = complaint.Status, ToStatus = complaint.Status,
            ChangedByAgentId = agentId, Notes = $"Inspection #{inspection.RoundNumber} report submitted.", ChangedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"Inspection report received for complaint {complaint.TicketNumber} — you can now set the billable amount.",
                "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of inspection report"); }
        await ComplaintMail.ToManagementAsync(_context, _emailService, _logger, complaint.TicketNumber, "Inspection Report Received",
            "The agent has submitted their inspection findings. Review them and set the billing decision and amount.");
        try { await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"The inspection for complaint {complaint.TicketNumber} is complete. Management will review the findings.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of inspection report"); }

        return Ok(new { success = true, message = "Inspection report submitted." });
    }

    // GET /api/portalcomplaint/agent/my-escalated
    [HttpGet("agent/my-escalated")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> GetMyEscalatedComplaints()
    {
        var agentId = GetUserId();
        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => c.EscalatedToAgentId == agentId
                || _context.ComplaintInspections.Any(i => i.ComplaintId == c.Id && i.AgentId == agentId))
            .OrderByDescending(c => c.EscalatedAt ?? c.CreatedAt)
            .ToListAsync();
        var complaintIds = complaints.Select(c => c.Id).ToList();
        var myInspections = await _context.ComplaintInspections
            .Where(i => i.AgentId == agentId && complaintIds.Contains(i.ComplaintId))
            .ToListAsync();

        var houseIds = complaints.Select(c => c.HouseId).Distinct().ToList();
        var houses = await _context.Houses.Where(h => houseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HouseNumber);
        var flatIds = complaints.Select(c => c.FlatId).Distinct().ToList();
        var flats = await _context.Flats.Where(f => flatIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var data = complaints.Select(c => new
        {
            c.Id,
            c.TicketNumber,
            ComplaintTypeName = c.ComplaintType.Name,
            c.Description,
            c.Status,
            c.IsBillable,
            HouseNumber = houses.GetValueOrDefault(c.HouseId, "-"),
            FlatName = flats.GetValueOrDefault(c.FlatId, "-"),
            c.EscalatedAt,
            c.EscalationNotes,
            c.AgentCompletedAt,
            c.TenantVerificationStatus,
            c.TenantRejectionReason,
            c.AgentRedoCount,
            c.CreatedAt,
            RepairAssignedToMe = c.EscalatedToAgentId == agentId,
            PendingInspection = myInspections.Any(i => i.ComplaintId == c.Id && i.ReportedAt == null),
            InspectionInstructions = myInspections.Where(i => i.ComplaintId == c.Id && i.ReportedAt == null).Select(i => i.Instructions).FirstOrDefault(),
            InspectionRequestedAt = myInspections.Where(i => i.ComplaintId == c.Id).Max(i => (DateTime?)i.RequestedAt),
            InspectionCount = myInspections.Count(i => i.ComplaintId == c.Id),
            // What the agent should do now: Inspection (assess only) vs Repair (physical fix) — never mixed.
            WorkType = myInspections.Any(i => i.ComplaintId == c.Id && i.ReportedAt == null) ? "Inspection"
                     : c.EscalatedToAgentId == agentId ? "Repair" : "InspectionDone"
        });

        return Ok(new { success = true, complaints = data });
    }

    // POST /api/portalcomplaint/{id}/agent-evidence
    [HttpPost("{id}/agent-evidence")]
    [Authorize(Roles = "Agent")]
    [RequestSizeLimit(25_000_000)]
    public async Task<IActionResult> UploadAgentEvidence(Guid id, [FromForm] List<IFormFile> images, [FromForm] List<IFormFile> documents)
    {
        var agentId = GetUserId();
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id && c.EscalatedToAgentId == agentId);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found or not escalated to you." });
        if (complaint.Status == "Closed") return BadRequest(new { success = false, message = "This complaint is already closed." });

        images ??= new List<IFormFile>();
        documents ??= new List<IFormFile>();

        var fileError = ComplaintFileRules.Validate(images, documents, 5);
        if (fileError != null) return BadRequest(new { success = false, message = fileError });

        var saveDir = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "complaint-attachments");
        Directory.CreateDirectory(saveDir);

        var attemptNumber = complaint.AgentRedoCount + 1;
        foreach (var file in images)
        {
            var fileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
            using var stream = new FileStream(Path.Combine(saveDir, fileName), FileMode.Create);
            await file.CopyToAsync(stream);
            _context.ComplaintAttachments.Add(new ComplaintAttachment
            {
                Id = Guid.NewGuid(),
                ComplaintId = id,
                FilePath = $"/complaint-attachments/{fileName}",
                FileType = "Image",
                FileSizeBytes = file.Length,
                UploadedAt = DateTime.UtcNow,
                Stage = "AgentCompletion",
                AttemptNumber = attemptNumber
            });
        }
        foreach (var file in documents)
        {
            var fileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
            using var stream = new FileStream(Path.Combine(saveDir, fileName), FileMode.Create);
            await file.CopyToAsync(stream);
            _context.ComplaintAttachments.Add(new ComplaintAttachment
            {
                Id = Guid.NewGuid(),
                ComplaintId = id,
                FilePath = $"/complaint-attachments/{fileName}",
                FileType = "Document",
                FileSizeBytes = file.Length,
                UploadedAt = DateTime.UtcNow,
                Stage = "AgentCompletion",
                AttemptNumber = attemptNumber
            });
        }
        await _context.SaveChangesAsync();
        return Ok(new { success = true });
    }

    // PATCH /api/portalcomplaint/{id}/agent-complete
    [HttpPatch("{id}/agent-complete")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> AgentComplete(Guid id, [FromBody] AgentCompleteDto dto)
    {
        var agentId = GetUserId();
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id && c.EscalatedToAgentId == agentId);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found or not escalated to you." });
        if (complaint.Status == "Closed") return BadRequest(new { success = false, message = "This complaint is already closed." });
        if (string.IsNullOrWhiteSpace(dto.Notes)) return BadRequest(new { success = false, message = "Completion notes are required." });

        var submittedAt = DateTime.UtcNow;
        complaint.AgentCompletionNotes = dto.Notes;
        complaint.AgentCompletedAt = submittedAt;
        complaint.TenantVerificationStatus = null;
        complaint.TenantRejectionReason = null;

        _context.ComplaintWorkAttempts.Add(new ComplaintWorkAttempt
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            AttemptNumber = complaint.AgentRedoCount + 1,
            Notes = dto.Notes,
            SubmittedAt = submittedAt
        });

        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = complaint.Status,
            ToStatus = complaint.Status,
            ChangedByAgentId = agentId,
            Notes = dto.Notes,
            ChangedAt = submittedAt
        });
        await _context.SaveChangesAsync();

        try { await _notificationService.SendToUserAsync(complaint.TenantId.ToString(), $"Please review the completed work for complaint {complaint.TicketNumber}.", "property", "Complaint", complaint.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of agent completion"); }

        return Ok(new { success = true, message = "Marked as completed. Awaiting tenant verification." });
    }

    // PATCH /api/portalcomplaint/{id}/charge-decision — tenant accepts (fix through the system) or declines a tenant-billed complaint
    [HttpPatch("{id}/charge-decision")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> ChargeDecision(Guid id, [FromBody] ComplaintChargeDecisionDto dto)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (!ComplaintChargeHelper.IsTenantBilled(complaint) || complaint.Status != "Approved" || complaint.CurrentApprovalStepOrder != null)
            return BadRequest(new { success = false, message = "This complaint is not waiting for your decision." });
        if (complaint.TenantChargeDecision != null)
            return BadRequest(new { success = false, message = "You have already made a decision on this complaint." });
        if (!dto.Accept && string.IsNullOrWhiteSpace(dto.Reason))
            return BadRequest(new { success = false, message = "Please tell us why you are declining." });

        var now = DateTime.UtcNow;
        complaint.TenantChargeDecidedAt = now;
        var originalStatus = complaint.Status;
        if (dto.Accept)
        {
            complaint.TenantChargeDecision = "Accepted";
        }
        else
        {
            complaint.TenantChargeDecision = "Declined";
            complaint.TenantChargeDeclineReason = dto.Reason!.Trim();
            complaint.Status = "Closed";
            complaint.ClosedAt = now;
        }
        _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            FromStatus = originalStatus,
            ToStatus = complaint.Status,
            ChangedByTenantId = tenantId,
            Notes = dto.Accept
                ? "Tenant chose to have this fixed through the system."
                : $"Tenant declined to fix this through the system: {complaint.TenantChargeDeclineReason}",
            ChangedAt = now
        });
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                dto.Accept
                    ? $"Tenant accepted the fix for complaint {complaint.TicketNumber}{(ComplaintChargeHelper.HasChargeAmount(complaint) ? " — awaiting payment of KES " + complaint.BillableAmount!.Value.ToString("N2") : " — ready to escalate")}."
                    : $"Tenant declined to fix complaint {complaint.TicketNumber} through the system. The ticket is closed.",
                "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of tenant charge decision"); }

        await ComplaintMail.ToManagementAsync(_context, _emailService, _logger, complaint.TicketNumber,
            dto.Accept ? "Tenant Accepted the Fix" : "Tenant Declined the Fix",
            dto.Accept
                ? (ComplaintChargeHelper.HasChargeAmount(complaint) ? $"The tenant chose to fix this through the system and must pay KES {complaint.BillableAmount!.Value:N2} (management can pay on their behalf)." : "The tenant chose to fix this through the system. It is ready to escalate to the agent.")
                : $"The tenant declined to fix this through the system. The ticket has been closed. Reason: {complaint.TenantChargeDeclineReason}");

        return Ok(new { success = true, message = dto.Accept
            ? (ComplaintChargeHelper.HasChargeAmount(complaint) ? "Accepted. Please complete the payment to proceed." : "Accepted. Management will arrange the fix.")
            : "Declined. This complaint has been closed." });
    }

    // POST /api/portalcomplaint/{id}/charge/pay — tenant pays the complaint charge by M-Pesa
    [HttpPost("{id}/charge/pay")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> PayCharge(Guid id, [FromBody] ComplaintChargePayDto dto)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });

        var (attempt, error) = await ComplaintChargeHelper.StartAsync(_context, _mpesaService, complaint, dto.PhoneNumber, "Tenant", null);
        if (attempt == null) return BadRequest(new { success = false, stillConfirming = error == ComplaintChargeHelper.StillConfirmingMessage, message = error });
        return Ok(new { success = true, message = "Payment initiated. Please check your phone.", data = new { checkoutRequestId = attempt.CheckoutRequestId, amount = attempt.Amount } });
    }

    // GET /api/portalcomplaint/charge/checkout-status/{checkoutRequestId}
    [HttpGet("charge/checkout-status/{checkoutRequestId}")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetChargeCheckoutStatus(string checkoutRequestId)
    {
        var tenantId = GetUserId();
        var attempt = await _context.ComplaintCheckoutAttempts.Include(a => a.Complaint)
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);
        var now = DateTime.UtcNow;
        if (attempt == null)
            return Ok(new { success = true, data = new { attemptStatus = "Processing",
                outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View("Processing", null, now, now, null, forStaff: false) } });
        if (attempt.Complaint?.TenantId != tenantId) return Forbid();
        var outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View(attempt.AttemptStatus, attempt.ResultCode,
            attempt.CreatedAt, now, attempt.MpesaReceiptNumber, forStaff: false, resultDesc: attempt.ResultDesc);
        return Ok(new { success = true, data = new { attemptStatus = attempt.AttemptStatus, attempt.ResultDesc, paidAt = attempt.Complaint?.TenantChargePaidAt, outcome } });
    }

    // POST /api/portalcomplaint/charge/mark-timeout/{checkoutRequestId}
    [HttpPost("charge/mark-timeout/{checkoutRequestId}")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> MarkChargeTimeout(string checkoutRequestId)
    {
        var tenantId = GetUserId();
        var attempt = await _context.ComplaintCheckoutAttempts.Include(a => a.Complaint)
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);
        if (attempt == null) return NotFound(new { success = false, message = "Checkout attempt not found." });
        if (attempt.Complaint?.TenantId != tenantId) return Forbid();
        if (attempt.ProcessedAt == null && attempt.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing)
        {
            // The screen stopped waiting. That is NOT a failure: M-Pesa has not answered and the tenant may still
            // have paid. "Unconfirmed" keeps the block on a second prompt until M-Pesa gives its final answer
            // (it used to be "Failed", which lifted the block and allowed a second charge).
            attempt.AttemptStatus = ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed;
            attempt.ResultDesc = "Still confirming with M-Pesa (the screen stopped waiting)";
            await _context.SaveChangesAsync();
        }
        return Ok(new { success = true, attemptStatus = attempt.AttemptStatus });
    }

    // PATCH /api/portalcomplaint/{id}/tenant-verify
    [HttpPatch("{id}/tenant-verify")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> TenantVerify(Guid id, [FromBody] TenantVerifyDto dto)
    {
        var tenantId = GetUserId();
        var complaint = await CurrentTenancyOf(tenantId).FirstOrDefaultAsync(c => c.Id == id);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.Status == "Closed") return BadRequest(new { success = false, message = "This complaint is already closed." });
        if (complaint.AgentCompletedAt == null) return BadRequest(new { success = false, message = "No completed work to verify yet." });

        var currentAttemptNumber = complaint.AgentRedoCount + 1;
        var workAttempt = await _context.ComplaintWorkAttempts
            .FirstOrDefaultAsync(w => w.ComplaintId == complaint.Id && w.AttemptNumber == currentAttemptNumber);

        if (dto.Verified)
        {
            var verdictAt = DateTime.UtcNow;
            complaint.TenantVerificationStatus = "Verified";
            complaint.TenantCompletedAt = verdictAt;

            if (workAttempt != null)
            {
                workAttempt.TenantVerdict = "Verified";
                workAttempt.TenantVerdictAt = verdictAt;
            }

            _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
            {
                Id = Guid.NewGuid(),
                ComplaintId = complaint.Id,
                FromStatus = complaint.Status,
                ToStatus = complaint.Status,
                ChangedByTenantId = tenantId,
                Notes = "Tenant verified agent's completed work.",
                ChangedAt = verdictAt
            });
            await _context.SaveChangesAsync();

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                    $"Complaint {complaint.TicketNumber} verified by tenant — ready for final close.",
                    "property", "Complaint", complaint.Id.ToString());
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of tenant verification"); }

            return Ok(new { success = true, message = "Verified. Management will finalize closure." });
        }
        else
        {
            if (string.IsNullOrWhiteSpace(dto.RejectionReason))
                return BadRequest(new { success = false, message = "A rejection reason is required." });

            var verdictAt = DateTime.UtcNow;

            if (workAttempt != null)
            {
                workAttempt.TenantVerdict = "Rejected";
                workAttempt.TenantVerdictReason = dto.RejectionReason;
                workAttempt.TenantVerdictAt = verdictAt;
            }

            complaint.TenantVerificationStatus = "Rejected";
            complaint.TenantRejectionReason = dto.RejectionReason;
            complaint.AgentRedoCount += 1;

            _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
            {
                Id = Guid.NewGuid(),
                ComplaintId = complaint.Id,
                FromStatus = complaint.Status,
                ToStatus = complaint.Status,
                ChangedByTenantId = tenantId,
                Notes = $"Rejected: {dto.RejectionReason}",
                ChangedAt = verdictAt
            });
            await _context.SaveChangesAsync();

            if (complaint.EscalatedToAgentId.HasValue)
            {
                try { await _notificationService.SendToUserAsync(complaint.EscalatedToAgentId.Value.ToString(), $"Complaint {complaint.TicketNumber} was rejected by the tenant: {dto.RejectionReason}. Please redo.", "property", "Complaint", complaint.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of rejection"); }
            }

            return Ok(new { success = true, message = "Rejected. Agent has been notified to redo the work." });
        }
    }

    // PATCH /api/portalcomplaint/landlord/{id}/final-approval
    [HttpPatch("landlord/{id}/final-approval")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> LandlordFinalApproval(Guid id, [FromBody] LandlordApprovalDto dto)
    {
        var landlordId = GetUserId();
        var complaint = await _context.Complaints.FirstOrDefaultAsync(c => c.Id == id && c.LandlordId == landlordId);
        if (complaint == null) return NotFound(new { success = false, message = "Complaint not found." });
        if (complaint.BillableTarget != "Management")
            return BadRequest(new { success = false, message = "This complaint does not require your approval." });
        if (complaint.CurrentApprovalStepOrder != null)
            return BadRequest(new { success = false, message = "Internal approval is still in progress." });
        if (!dto.Approved && string.IsNullOrWhiteSpace(dto.Notes))
            return BadRequest(new { success = false, message = "Please give a reason for rejecting." });
        var existingDecision = await _context.ComplaintLandlordDecisions
            .FirstOrDefaultAsync(d => d.ComplaintId == complaint.Id && d.ApprovalAttemptNumber == complaint.ApprovalAttemptNumber);
        if (existingDecision != null)
            return BadRequest(new { success = false, message = "You have already actioned this approval attempt." });

        var decidedAt = DateTime.UtcNow;
        complaint.LandlordActionedAt = decidedAt;
        complaint.LandlordDecision = dto.Approved ? "Approved" : "Rejected";
        complaint.LandlordDecisionNotes = dto.Notes;
        complaint.FinalDecision = dto.Approved ? "Approved" : "Rejected";
        complaint.FinalDecisionAt = decidedAt;

        _context.ComplaintLandlordDecisions.Add(new ComplaintLandlordDecision
        {
            Id = Guid.NewGuid(),
            ComplaintId = complaint.Id,
            ApprovalAttemptNumber = complaint.ApprovalAttemptNumber,
            Decision = dto.Approved ? "Approved" : "Rejected",
            Notes = dto.Notes,
            DecidedAt = decidedAt,
            DecidedByLandlordId = landlordId
        });

        if (dto.Approved)
        {
            if (complaint.BillableAmount == null || complaint.BillableAmount <= 0)
                return BadRequest(new { success = false, message = "This complaint has no valid billable amount to deduct." });

            _context.Deductions.Add(new Deduction
            {
                Id = Guid.NewGuid(),
                LandlordId = complaint.LandlordId,
                TenantId = complaint.TenantId,
                HouseId = complaint.HouseId,
                FlatId = complaint.FlatId,
                ComplaintId = complaint.Id,
                Amount = complaint.BillableAmount.Value,
                Description = $"Complaint {complaint.TicketNumber} — {complaint.BillableExplanation}",
                DeductionMonth = decidedAt.Month,
                DeductionYear = decidedAt.Year,
                CreatedAt = DateTime.UtcNow
            });

            var landlordForEmail = await _context.Landlords.FirstOrDefaultAsync(l => l.Id == landlordId);
            try
            {
                if (landlordForEmail != null)
                    await _emailService.SendDeductionCreatedEmailAsync(landlordForEmail.Email, landlordForEmail.FirstName, complaint.TicketNumber, complaint.BillableAmount.Value, complaint.BillableExplanation, landlordForEmail.Id.ToString(), true);
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send deduction email to landlord"); }
            try { await _notificationService.SendToUserAsync(complaint.LandlordId.ToString(), $"A deduction of KES {complaint.BillableAmount.Value:N2} has been created on complaint {complaint.TicketNumber}.", "property", "Complaint", complaint.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify landlord of deduction"); }
        }
        else
        {
            complaint.NeedsResubmission = true;
            complaint.Status = "Rejected";
        }

        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"Landlord {(dto.Approved ? "approved" : "rejected")} complaint {complaint.TicketNumber}.",
                "property", "Complaint", complaint.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of landlord's final decision"); }

        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();

            foreach (var mgr in managementUsers)
            {
                try { await _emailService.SendLandlordDecisionEmailAsync(mgr.Email, mgr.FirstName, complaint.TicketNumber, complaint.LandlordDecision!, complaint.LandlordDecisionNotes, complaint.BillableAmount, mgr.Id.ToString(), false); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send landlord-decision email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to process landlord-decision management emails"); }

        return Ok(new { success = true, message = dto.Approved ? "Approved. Deduction recorded." : "Rejected." });
    }

    // GET /api/portalcomplaint/landlord/my-deductions
    [HttpGet("landlord/my-deductions")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetMyDeductions([FromQuery] int? month = null, [FromQuery] int? year = null, [FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null)
    {
        var landlordId = GetUserId();
        var query = _context.Deductions.Where(d => d.LandlordId == landlordId);
        if (month.HasValue) query = query.Where(d => d.DeductionMonth == month.Value);
        if (year.HasValue) query = query.Where(d => d.DeductionYear == year.Value);
        if (fromDate.HasValue) query = query.Where(d => d.CreatedAt >= fromDate.Value);
        if (toDate.HasValue) query = query.Where(d => d.CreatedAt.Date <= toDate.Value.Date);

        var deductions = await query.OrderByDescending(d => d.CreatedAt).ToListAsync();

        var tenantIds = deductions.Select(d => d.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants.Where(t => tenantIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");
        var houseIds = deductions.Select(d => d.HouseId).Distinct().ToList();
        var houses = await _context.Houses.Where(h => houseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HouseNumber);
        var complaintIds = deductions.Select(d => d.ComplaintId).Distinct().ToList();
        var complaints = await _context.Complaints.Where(c => complaintIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.TicketNumber);

        var data = deductions.Select(d => new
        {
            d.Id,
            d.ComplaintId,
            TenantName = tenants.GetValueOrDefault(d.TenantId, "-"),
            HouseNumber = houses.GetValueOrDefault(d.HouseId, "-"),
            TicketNumber = complaints.GetValueOrDefault(d.ComplaintId, "-"),
            d.Amount,
            d.Description,
            d.DeductionMonth,
            d.DeductionYear,
            d.CreatedAt
        });

        return Ok(new { success = true, deductions = data, totalAmount = deductions.Sum(d => d.Amount) });
    }

    // GET /api/portalcomplaint/my-approval-queue
    [HttpGet("my-approval-queue")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetMyApprovalQueue()
    {
        var tenantId = GetUserId();
        if (tenantId == Guid.Empty)
            return Unauthorized(new { success = false, message = "Invalid token." });

        var complaints = await CurrentTenancyOf(tenantId)
            .Include(c => c.ComplaintType)
            .Include(c => c.Attachments)
            .Where(c => c.AgentCompletedAt != null
                     && c.TenantVerificationStatus == null
                     && !c.IsDeleted)
            .OrderByDescending(c => c.AgentCompletedAt)
            .ToListAsync();

        var result = complaints.Select(c => new
        {
            id = c.Id,
            ticketNumber = c.TicketNumber,
            complaintTypeId = c.ComplaintTypeId,
            complaintTypeName = c.ComplaintType?.Name,
            description = c.Description,
            status = c.Status,
            createdAt = c.CreatedAt,
            agentCompletedAt = c.AgentCompletedAt,
            agentCompletionNotes = c.AgentCompletionNotes,
            attachments = c.Attachments
                .Where(a => a.Stage == "AgentCompletion")
                .Select(a => new { a.FilePath, a.FileType, a.FileSizeBytes, a.UploadedAt })
        }).ToList();

        return Ok(new { success = true, complaints = result });
    }

    // GET /api/portalcomplaint/landlord/my-approval-queue
    [HttpGet("landlord/my-approval-queue")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordApprovalQueue()
    {
        var landlordId = GetUserId();
        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => c.LandlordId == landlordId && c.BillableTarget == "Management" && c.CurrentApprovalStepOrder == null && string.IsNullOrEmpty(c.LandlordDecision))
            .OrderBy(c => c.ReviewedAt)
            .ToListAsync();

        var data = new List<object>();
        foreach (var c in complaints)
            data.Add(await ComplaintDetailHelper.BuildAsync(_context, c, "Landlord"));

        return Ok(new { success = true, complaints = data });
    }

    // GET /api/portalcomplaint/landlord/my-approval-history
    [HttpGet("landlord/my-approval-history")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordApprovalHistory([FromQuery] int limit = 500)
    {
        var landlordIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(landlordIdStr, out var landlordId))
            return Unauthorized();

        var decisions = await _context.ComplaintLandlordDecisions
            .Where(d => d.DecidedByLandlordId == landlordId)
            .OrderByDescending(d => d.DecidedAt)
            .Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        var complaintIds = decisions.Select(d => d.ComplaintId).Distinct().ToList();
        var complaints = await _context.Complaints
            .Include(c => c.ComplaintType)
            .Where(c => complaintIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c);

        var tenantIds = complaints.Values.Select(c => c.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var data = decisions.Select(d =>
        {
            complaints.TryGetValue(d.ComplaintId, out var c);
            return new
            {
                d.Id,
                complaintId = d.ComplaintId,
                ticketNumber = c?.TicketNumber,
                complaintTypeName = c?.ComplaintType?.Name,
                tenantName = c != null && tenants.TryGetValue(c.TenantId, out var tn) ? tn : null,
                billableAmount = c?.BillableAmount,
                d.ApprovalAttemptNumber,
                decision = d.Decision,
                notes = d.Notes,
                decidedAt = d.DecidedAt
            };
        }).ToList();

        return Ok(new { success = true, data = data });
    }

    // GET /api/portalcomplaint/my-verification-history
    [HttpGet("my-verification-history")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetMyVerificationHistory([FromQuery] int limit = 500)
    {
        var tenantId = GetUserId();
        if (tenantId == Guid.Empty)
            return Unauthorized(new { success = false, message = "Invalid token." });

        var data = await (
            from w in _context.ComplaintWorkAttempts
            join c in CurrentTenancyOf(tenantId) on w.ComplaintId equals c.Id
            where (w.TenantVerdict == "Verified" || w.TenantVerdict == "Rejected")
            orderby w.TenantVerdictAt descending
            select new
            {
                w.Id,
                complaintId = c.Id,
                ticketNumber = c.TicketNumber,
                complaintTypeName = c.ComplaintType.Name,
                attemptNumber = w.AttemptNumber,
                verdict = w.TenantVerdict,
                verdictReason = w.TenantVerdictReason,
                verdictAt = w.TenantVerdictAt
            }
        ).Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        return Ok(new { success = true, history = data });
    }
}

public class CreateComplaintDto
{
    public Guid ComplaintTypeId { get; set; }
    public string Description { get; set; } = string.Empty;
}

public class AgentCompleteDto
{
    public string? Notes { get; set; }
}

public class TenantVerifyDto
{
    public bool Verified { get; set; }
    public string? RejectionReason { get; set; }
}

public class LandlordApprovalDto { public bool Approved { get; set; } public string? Notes { get; set; } }

public class ComplaintChargeDecisionDto
{
    public bool Accept { get; set; }
    public string? Reason { get; set; }
}
