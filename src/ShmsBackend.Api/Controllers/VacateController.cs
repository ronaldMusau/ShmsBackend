using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Models.Enums;
using System.Security.Claims;

namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/vacate")]
[Authorize]
public class VacateController : ControllerBase
{
    private readonly ShmsDbContext _context;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<VacateController> _logger;
    private readonly IPaymentService _paymentService;
    private readonly IMpesaService _mpesaService;
    private readonly ICacheHelper _cacheHelper;
    private readonly VacateOwedCalculator _vacateOwedCalculator;
    private readonly VacateClosureService _vacateClosureService;
    private readonly LeavingBalanceService _leavingBalanceService;

    public VacateController(
        ShmsDbContext context,
        IEmailService emailService,
        INotificationService notificationService,
        ILogger<VacateController> logger,
        IPaymentService paymentService,
        IMpesaService mpesaService,
        ICacheHelper cacheHelper,
        VacateOwedCalculator vacateOwedCalculator,
        VacateClosureService vacateClosureService,
        LeavingBalanceService leavingBalanceService)
    {
        _context = context;
        _emailService = emailService;
        _notificationService = notificationService;
        _logger = logger;
        _paymentService = paymentService;
        _mpesaService = mpesaService;
        _cacheHelper = cacheHelper;
        _vacateOwedCalculator = vacateOwedCalculator;
        _vacateClosureService = vacateClosureService;
        _leavingBalanceService = leavingBalanceService;
    }

    private Guid GetCallerId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    // GET /api/vacate/eligibility/{tenantId}
    [HttpGet("eligibility/{tenantId:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Tenant")]
    public async Task<IActionResult> GetEligibility(Guid tenantId)
    {
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (callerRole == "Tenant" && GetCallerId() != tenantId)
            return Forbid();

        var tenant = await _context.Tenants
            .Include(t => t.House)
                .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == tenantId && !t.IsDeleted);

        if (tenant == null)
            return NotFound(new { success = false, message = "Tenant not found." });

        if (tenant.House == null || tenant.House.Flat == null)
            return BadRequest(new { success = false, message = "Tenant is not assigned to a house." });

        // Vacate arrears = only rows whose due date has passed — a partially prepaid future month isn't owed yet.
        // STRICT overdue test — not the looser "payable now" duePayments query in PaymentController/
        // PortalPaymentController, which includes the current month before its due date.
        var todayUtc = ShmsBackend.Api.Utilities.Eat.Today;
        var arrears = await _context.Payments
            .Where(p => p.TenantId == tenantId
                && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted
                && p.DueDate < todayUtc
                && (p.PaymentStatus == PaymentTransactionStatus.Overdue
                    || p.PaymentStatus == PaymentTransactionStatus.Pending
                    || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid))
            .SumAsync(p => p.Balance);

        // No vacate month chosen yet — anchor at the current month: "paid credit that's at risk if they vacate".
        // CreateRequest re-checks against the chosen month, which can only give the same or a smaller figure.
        var nowUtc = ShmsBackend.Api.Utilities.Eat.Now;
        var advanceCredit = await _paymentService.GetForfeitableAdvanceAsync(
            tenantId, tenant.House.Id, tenant.TenancyCycle, nowUtc.Month, nowUtc.Year);

        var today = ShmsBackend.Api.Utilities.Eat.Now.Day;
        var deadlineDay = tenant.House.Flat.VacateNoticeDeadlineDay;
        var windowOpen = today <= deadlineDay;

        // An approved notice keeps Status "Approved" after the tenancy is closed out; ClosedAt marks it as finished, so a
        // tenant who comes back for a new tenancy is not held by the old one (1 Jan 2027).
        var activeRequest = await _context.VacateRequests.FirstOrDefaultAsync(r =>
            r.TenantId == tenantId && !r.IsDeleted && r.Status != "Closed" && r.Status != "Cancelled" && r.ClosedAt == null);

        return Ok(new
        {
            success = true,
            data = new
            {
                hasArrears = arrears > 0,
                arrearsAmount = arrears,
                hasAdvanceCredit = advanceCredit > 0,
                advanceCreditAmount = advanceCredit,
                windowOpen,
                vacateNoticeDeadlineDay = deadlineDay,
                // The months the tenant may choose, worked out here (Nairobi time) so the screens offer exactly
                // what CreateRequest accepts, whatever the phone's own date says.
                allowedMonths = AllowedVacateMonths(ShmsBackend.Api.Utilities.Eat.Now)
                    .Select(m => new { month = m.Month, year = m.Year, label = m.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture) }),
                sitDeposit = tenant.House.Flat.SitDeposit,
                depositFee = tenant.House.DepositFee,
                activeRequestId = activeRequest?.Id
            }
        });
    }

    /// <summary>The months a tenant may move out by: this month (Nairobi) and the next five, as the 1st of each month.</summary>
    internal static List<DateTime> AllowedVacateMonths(DateTime nairobiNow)
    {
        var first = new DateTime(nairobiNow.Year, nairobiNow.Month, 1);
        return Enumerable.Range(0, 6).Select(first.AddMonths).ToList();
    }

    // POST /api/vacate/request
    [HttpPost("request")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Agent,Tenant")]
    public async Task<IActionResult> CreateRequest([FromBody] CreateVacateRequestDto dto)
    {
        var callerId = GetCallerId();
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;

        if (callerRole == "Tenant" && callerId != dto.TenantId)
            return Forbid();

        var tenant = await _context.Tenants
            .Include(t => t.House)
                .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == dto.TenantId && !t.IsDeleted);

        if (tenant == null)
            return NotFound(new { success = false, message = "Tenant not found." });

        if (tenant.House == null || tenant.House.Flat == null)
            return BadRequest(new { success = false, message = "Tenant is not assigned to a house." });

        if (callerRole == "Tenant" && TenantAccessHelper.IsReadOnlyUntilMoveIn(tenant))
            return BadRequest(new { success = false, message = "Your account is read-only until your move-in month arrives." });

        if (callerRole == "Tenant" && ShmsBackend.Api.Utilities.Eat.Now.Day > tenant.House.Flat.VacateNoticeDeadlineDay)
            return BadRequest(new { success = false, message = "Vacate notice window has closed for this month." });

        // Vacate arrears = only rows whose due date has passed — a partially prepaid future month isn't owed yet.
        // STRICT overdue test — not the looser "payable now" duePayments query in PaymentController/
        // PortalPaymentController, which includes the current month before its due date.
        var todayUtc = ShmsBackend.Api.Utilities.Eat.Today;
        var arrears = await _context.Payments
            .Where(p => p.TenantId == dto.TenantId
                && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted
                && p.DueDate < todayUtc
                && (p.PaymentStatus == PaymentTransactionStatus.Overdue
                    || p.PaymentStatus == PaymentTransactionStatus.Pending
                    || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid))
            .SumAsync(p => p.Balance);

        if (arrears > 0)
        {
            try { await _emailService.SendVacateArrearsBlockEmailAsync(tenant.Email, tenant.FirstName, arrears, tenant.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send arrears block email"); }

            try { await _notificationService.SendToUserAsync(dto.TenantId.ToString(), $"You have KES {arrears:N2} in arrears. Please clear this before your vacate request can proceed.", "property", "Vacate"); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of arrears block"); }

            return BadRequest(new
            {
                success = false,
                errorType = "ArrearsBlock",
                arrearsAmount = arrears,
                message = "Outstanding arrears must be cleared before vacating."
            });
        }

        DateTime requestDate;
        try { requestDate = new DateTime(dto.VacateYear, dto.VacateMonth, 1); }
        catch { return BadRequest(new { success = false, message = "Invalid vacate month or year." }); }

        var now = ShmsBackend.Api.Utilities.Eat.Now;
        var allowed = AllowedVacateMonths(now);
        if (!allowed.Contains(requestDate))
            return BadRequest(new { success = false, message = "Vacate month must be between now and 5 months from today." });

        // Checked after the month is validated, since the figure is anchored to the chosen vacate month: only
        // money paid for months after it is at risk. Never larger than what GetEligibility showed (anchored at now).
        if (callerRole == "Tenant")
        {
            var advanceCredit = await _paymentService.GetForfeitableAdvanceAsync(
                dto.TenantId, tenant.House.Id, tenant.TenancyCycle, dto.VacateMonth, dto.VacateYear);
            if (advanceCredit > 0)
                return BadRequest(new
                {
                    success = false,
                    errorType = "AdvanceCreditBlock",
                    advanceCreditAmount = advanceCredit,
                    message = $"You have KES {advanceCredit:N2} paid for months after your chosen vacate month — please contact management to arrange vacating; advance payments are not refunded."
                });
        }

        var existingRequest = await _context.VacateRequests.AnyAsync(r =>
            r.TenantId == dto.TenantId && r.Status != "Closed" && r.Status != "Cancelled" && r.ClosedAt == null && !r.IsDeleted);
        if (existingRequest)
            return BadRequest(new { success = false, message = "A vacate request already exists for this tenancy." });

        var agentAssignment = await _context.AgentFlats
            .Include(af => af.Agent)
            .FirstOrDefaultAsync(af => af.FlatId == tenant.House.FlatId);

        if (agentAssignment == null)
            return BadRequest(new
            {
                success = false,
                errorType = "NoAgentAssigned",
                message = "No agent is currently assigned to this flat. Please raise a complaint or contact management before proceeding with vacating."
            });

        var vacateRequest = new VacateRequest
        {
            Id = Guid.NewGuid(),
            TenantId = dto.TenantId,
            TenancyCycle = tenant.TenancyCycle,
            HouseId = tenant.House.Id,
            FlatId = tenant.House.Flat.Id,
            LandlordId = tenant.House.Flat.LandlordId,
            Status = "Open",
            VacateMonth = dto.VacateMonth,
            VacateYear = dto.VacateYear,
            SitDeposit = tenant.House.Flat.SitDeposit,
            AssignedAgentId = agentAssignment.AgentId,
            InspectionAssignedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.VacateRequests.Add(vacateRequest);
        await _context.SaveChangesAsync();

        var agent = agentAssignment.Agent;
        var houseNumber = tenant.House.HouseNumber;

        try { await _emailService.SendVacateAssignedAgentEmailAsync(agent.Email, agent.FirstName, houseNumber, agent.Id.ToString(), true); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate inspection email to agent {AgentId}", agent.Id); }

        try { await _notificationService.SendToUserAsync(agent.Id.ToString(), $"You have a new vacate inspection assigned for house {houseNumber}.", "property", "Vacate", vacateRequest.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of vacate inspection assignment"); }

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"A new vacate request has been raised for house {houseNumber}.",
                "property", "Vacate", vacateRequest.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of new vacate request"); }

        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
            foreach (var mgr in managementUsers)
            {
                try { await _emailService.SendVacateSubmittedManagementEmailAsync(mgr.Email, mgr.FirstName, houseNumber, mgr.Id.ToString(), false); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate submitted email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for vacate submitted email"); }

        return Ok(new { success = true, data = new { vacateRequest.Id } });
    }

    // PATCH /api/vacate/{id}/cancel
    [HttpPatch("{id:guid}/cancel")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Agent,Tenant")]
    public async Task<IActionResult> CancelRequest(Guid id, [FromBody] CancelVacateRequestDto dto)
    {
        var callerId = GetCallerId();
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;

        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (callerRole == "Tenant" && callerId != vacateRequest.TenantId)
            return Forbid();

        // An approved vacate is final for every role — whatever its ClosedAt, successor or settlement state.
        // A settlement row (voided or not) is only ever created on approval, so it proves the request was
        // approved at some point even if an appeal has since moved it off "Approved".
        if (vacateRequest.Status == "Approved"
            || await _context.VacateSettlements.AnyAsync(s => s.VacateRequestId == id))
            return BadRequest(new { success = false, message = "This vacate request has been approved. An approved vacate is final and can't be cancelled or reversed." });

        if (vacateRequest.Status == "Closed" || vacateRequest.Status == "Cancelled")
            return BadRequest(new { success = false, message = "This vacate request cannot be cancelled." });

        var paidSuccessor = await _context.Tenants.AnyAsync(t =>
            t.HouseId == vacateRequest.HouseId
            && t.Id != vacateRequest.TenantId
            && !t.IsDeleted
            && t.TenantStatus != TenantStatus.SettlingVacate
            && t.HasCompletedInitialPayment);
        if (paidSuccessor)
            return BadRequest(new { success = false, message = "A new tenant has already been confirmed for this house. This vacate request can no longer be cancelled." });

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        var house = await _context.Houses
            .Include(h => h.Flat)
            .FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        // Settlement-exists gate
        var existingSettlement = await _context.VacateSettlements.AnyAsync(s => s.VacateRequestId == id && !s.IsVoided);

        if (existingSettlement)
        {
            if (callerRole == "Tenant")
                return BadRequest(new { success = false, message = "This request has already been finalized. Please contact management to cancel it." });

            if (string.IsNullOrWhiteSpace(dto?.Reason))
                return BadRequest(new { success = false, message = "A cancellation reason is required for post-settlement cancellation." });

            var settlements = await _context.VacateSettlements
                .Where(s => s.VacateRequestId == id && !s.IsVoided)
                .ToListAsync();
            foreach (var s in settlements)
                s.IsVoided = true;

            var forfeited = await _context.VacateForfeitedAdvances
                .Where(f => f.VacateRequestId == id && !f.IsVoided)
                .ToListAsync();
            foreach (var f in forfeited)
                f.IsVoided = true;

            var reasonNote = $"Cancelled post-settlement by management. Reason: {dto.Reason}";
            vacateRequest.FinalRemarks = string.IsNullOrWhiteSpace(vacateRequest.FinalRemarks)
                ? reasonNote
                : $"{vacateRequest.FinalRemarks}\n{reasonNote}";

            if (tenant != null)
            {
                try { await _emailService.SendVacateSettlementReversedEmailAsync(tenant.Email, tenant.FirstName, houseNumber, tenant.Id.ToString(), true); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send settlement reversal email to tenant"); }

                try { await _notificationService.SendToUserAsync(vacateRequest.TenantId.ToString(), "Your vacate request was cancelled and any forfeited amounts have been restored to your account.", "property", "Vacate", vacateRequest.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of settlement reversal"); }
            }
        }

        // Revert SettlingVacate → Active
        if (tenant != null && tenant.TenantStatus == TenantStatus.SettlingVacate)
            tenant.TenantStatus = TenantStatus.Active;

        // Backfill missing payment rows from VacateMonth/Year through current month

        if (tenant != null && house?.Flat != null)
        {
            var flat = house.Flat;
            var now = ShmsBackend.Api.Utilities.Eat.Now;

            var cursorYear = vacateRequest.VacateYear;
            var cursorMonth = vacateRequest.VacateMonth;

            while (cursorYear < now.Year || (cursorYear == now.Year && cursorMonth <= now.Month))
            {
                // Same "month already covered" check as GenerateMonthlyPaymentsAsync — an initial-payment row
                // counts, since its rent portion already covers the move-in month.
                var exists = await _context.Payments.AnyAsync(p =>
                    p.TenantId == tenant.Id &&
                    p.Month == cursorMonth &&
                    p.Year == cursorYear &&
                    p.TenancyCycle == tenant.TenancyCycle &&
                    p.HouseId == tenant.HouseId &&
                    !p.IsDeleted);

                if (!exists)
                {
                    var rentDueDay = Math.Min(flat.RentDueDay, DateTime.DaysInMonth(cursorYear, cursorMonth));
                    var dueDate = new DateTime(cursorYear, cursorMonth, rentDueDay);

                    // Same rate lookup as CreateInitialPaymentAsync: the latest unapplied rent change effective
                    // by this month, else the house's current rent.
                    var effectiveRentFee = (await _vacateOwedCalculator.PriceForMonthAsync(house, cursorMonth, cursorYear)).Rent;
                    var totalDue = effectiveRentFee;

                    _context.Payments.Add(new Payment
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenant.Id,
                        HouseId = house.Id,
                        FlatId = flat.Id,
                        LandlordId = flat.LandlordId,
                        Amount = totalDue,
                        AmountPaid = 0,
                        Balance = totalDue,
                        RentAmount = effectiveRentFee,
                        ServiceChargeAmount = 0m,
                        PaymentStatus = PaymentTransactionStatus.Pending,
                        PaymentType = PaymentType.Rent,
                        PhoneNumber = tenant.PhoneNumber,
                        DueDate = dueDate,
                        Month = cursorMonth,
                        Year = cursorYear,
                        TenancyCycle = tenant.TenancyCycle,
                        Description = $"Monthly rent - {new DateTime(cursorYear, cursorMonth, 1):MMMM yyyy}",
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
                }

                cursorMonth++;
                if (cursorMonth > 12) { cursorMonth = 1; cursorYear++; }
            }
        }

        vacateRequest.Status = "Cancelled";
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        if (vacateRequest.AssignedAgentId.HasValue)
        {
            var agent = await _context.Agents.FindAsync(vacateRequest.AssignedAgentId.Value);
            if (agent != null)
            {
                try { await _emailService.SendVacateCancelledAgentEmailAsync(agent.Email, agent.FirstName, houseNumber, agent.Id.ToString(), true); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate cancelled email to agent {AgentId}", agent.Id); }

                try { await _notificationService.SendToUserAsync(agent.Id.ToString(), $"Vacate request for house {houseNumber} has been cancelled.", "property", "Vacate", vacateRequest.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of vacate cancellation"); }
            }
        }

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"Vacate request for house {houseNumber} has been cancelled.",
                "property", "Vacate", vacateRequest.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of vacate cancellation"); }

        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
            foreach (var mgr in managementUsers)
            {
                try { await _emailService.SendVacateCancelledManagementEmailAsync(mgr.Email, mgr.FirstName, houseNumber, mgr.Id.ToString(), false); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate cancelled email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for vacate cancelled email"); }

        return Ok(new { success = true, data = new { vacateRequest.Status } });
    }

    // GET /api/vacate/agent/my-requests
    [HttpGet("agent/my-requests")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> GetMyAgentRequests()
    {
        var callerId = GetCallerId();

        var requests = await _context.VacateRequests
            .Where(v => v.AssignedAgentId == callerId && !v.IsDeleted)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync();

        var tenantIds = requests.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var houseIds = requests.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = requests.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var data = requests.Select(v => new
        {
            v.Id,
            v.Status,
            v.VacateMonth,
            v.VacateYear,
            v.InspectionAssignedAt,
            v.InspectionSubmittedAt,
            tenantName = tenants.GetValueOrDefault(v.TenantId, ""),
            houseNumber = houses.GetValueOrDefault(v.HouseId, ""),
            flatName = flats.GetValueOrDefault(v.FlatId, "")
        });

        return Ok(new { success = true, data });
    }

    // GET /api/vacate/agent/{id}
    [HttpGet("agent/{id:guid}")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> GetAgentRequest(Guid id)
    {
        var callerId = GetCallerId();

        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
                .ThenInclude(l => l.Attachments)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.AssignedAgentId != callerId)
            return Forbid();

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        var house = await _context.Houses
            .Include(h => h.Flat)
            .FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);

        return Ok(new
        {
            success = true,
            data = new
            {
                vacateRequest.Id,
                vacateRequest.Status,
                vacateRequest.VacateMonth,
                vacateRequest.VacateYear,
                vacateRequest.SitDeposit,
                vacateRequest.InspectionAssignedAt,
                vacateRequest.InspectionSubmittedAt,
                vacateRequest.CreatedAt,
                tenantName = tenant != null ? $"{tenant.FirstName} {tenant.LastName}" : "",
                houseNumber = house?.HouseNumber ?? "",
                flatName = house?.Flat?.FlatName ?? "",
                inspectionLines = vacateRequest.InspectionLines
                    .OrderBy(l => l.LineOrder)
                    .Select(l => new
                    {
                        l.Id,
                        l.Description,
                        l.LineOrder,
                        l.CreatedAt,
                        attachments = l.Attachments.Select(a => new
                        {
                            a.Id,
                            a.FilePath,
                            a.FileType,
                            a.FileSizeBytes,
                            a.UploadedAt
                        })
                    })
            }
        });
    }

    // POST /api/vacate/{id}/inspection-lines
    [HttpPost("{id:guid}/inspection-lines")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> AddInspectionLine(Guid id, [FromBody] AddVacateInspectionLineDto dto)
    {
        var callerId = GetCallerId();

        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.AssignedAgentId != callerId)
            return Forbid();

        if (vacateRequest.Status != "Open")
            return BadRequest(new { success = false, message = "Inspection lines can only be added to an open vacate request." });

        if (vacateRequest.InspectionSubmittedAt != null)
            return BadRequest(new { success = false, message = "This inspection has already been submitted." });

        var maxOrder = await _context.VacateInspectionLines
            .Where(l => l.VacateRequestId == id)
            .Select(l => (int?)l.LineOrder)
            .MaxAsync() ?? 0;

        var line = new VacateInspectionLine
        {
            Id = Guid.NewGuid(),
            VacateRequestId = id,
            Description = dto.Description,
            LineOrder = maxOrder + 1,
            CreatedAt = DateTime.UtcNow
        };

        _context.VacateInspectionLines.Add(line);
        await _context.SaveChangesAsync();

        return Ok(new { success = true, data = new { line.Id, line.LineOrder } });
    }

    // POST /api/vacate/inspection-lines/{lineId}/attachments
    [HttpPost("inspection-lines/{lineId:guid}/attachments")]
    [Authorize(Roles = "Agent")]
    [RequestSizeLimit(25_000_000)]
    public async Task<IActionResult> UploadInspectionAttachments(Guid lineId, [FromForm] List<IFormFile> images)
    {
        var callerId = GetCallerId();

        var line = await _context.VacateInspectionLines
            .Include(l => l.VacateRequest)
            .FirstOrDefaultAsync(l => l.Id == lineId);

        if (line == null || line.VacateRequest == null || line.VacateRequest.IsDeleted)
            return NotFound(new { success = false, message = "Inspection line not found." });

        var vacateRequest = line.VacateRequest;

        if (vacateRequest.AssignedAgentId != callerId)
            return Forbid();

        if (vacateRequest.Status != "Open")
            return BadRequest(new { success = false, message = "Attachments can only be added to an open vacate request." });

        if (vacateRequest.InspectionSubmittedAt != null)
            return BadRequest(new { success = false, message = "This inspection has already been submitted." });

        images ??= new List<IFormFile>();

        const long maxFileSize = 4 * 1024 * 1024;
        foreach (var file in images)
            if (file.Length > maxFileSize)
                return BadRequest(new { success = false, message = $"{file.FileName} exceeds the 4MB limit." });

        var vacateRequestId = vacateRequest.Id;
        var saveDir = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "vacate-attachments", vacateRequestId.ToString());
        Directory.CreateDirectory(saveDir);

        var created = new List<object>();
        foreach (var file in images)
        {
            var fileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
            using var stream = new FileStream(Path.Combine(saveDir, fileName), FileMode.Create);
            await file.CopyToAsync(stream);

            var attachment = new VacateInspectionLineAttachment
            {
                Id = Guid.NewGuid(),
                VacateInspectionLineId = lineId,
                VacateRequestId = vacateRequestId,
                FileType = "Image",
                FilePath = $"/vacate-attachments/{vacateRequestId}/{fileName}",
                FileSizeBytes = file.Length,
                UploadedAt = DateTime.UtcNow
            };
            _context.VacateInspectionLineAttachments.Add(attachment);
            created.Add(new { attachment.Id, attachment.FilePath });
        }

        await _context.SaveChangesAsync();
        return Ok(new { success = true, data = created });
    }

    // DELETE /api/vacate/inspection-lines/{lineId}
    [HttpDelete("inspection-lines/{lineId:guid}")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> DeleteInspectionLine(Guid lineId)
    {
        var callerId = GetCallerId();

        var line = await _context.VacateInspectionLines
            .Include(l => l.VacateRequest)
            .Include(l => l.Attachments)
            .FirstOrDefaultAsync(l => l.Id == lineId);

        if (line == null || line.VacateRequest == null || line.VacateRequest.IsDeleted)
            return NotFound(new { success = false, message = "Inspection line not found." });

        var vacateRequest = line.VacateRequest;

        if (vacateRequest.AssignedAgentId != callerId)
            return Forbid();

        if (vacateRequest.Status != "Open")
            return BadRequest(new { success = false, message = "Inspection lines can only be removed from an open vacate request." });

        if (vacateRequest.InspectionSubmittedAt != null)
            return BadRequest(new { success = false, message = "This inspection has already been submitted." });

        var vacateRequestId = vacateRequest.Id;
        foreach (var attachment in line.Attachments)
        {
            var diskPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot",
                "vacate-attachments", vacateRequestId.ToString(),
                Path.GetFileName(attachment.FilePath));
            try { if (System.IO.File.Exists(diskPath)) System.IO.File.Delete(diskPath); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to delete attachment file {FilePath}", diskPath); }
        }

        _context.VacateInspectionLineAttachments.RemoveRange(line.Attachments);
        _context.VacateInspectionLines.Remove(line);
        await _context.SaveChangesAsync();

        return Ok(new { success = true });
    }

    // PATCH /api/vacate/{id}/submit-inspection
    [HttpPatch("{id:guid}/submit-inspection")]
    [Authorize(Roles = "Agent")]
    public async Task<IActionResult> SubmitInspection(Guid id)
    {
        var callerId = GetCallerId();

        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.AssignedAgentId != callerId)
            return Forbid();

        if (vacateRequest.Status != "Open")
            return BadRequest(new { success = false, message = "This vacate request cannot be submitted." });

        if (vacateRequest.InspectionSubmittedAt != null)
            return BadRequest(new { success = false, message = "This inspection has already been submitted." });

        var hasLines = await _context.VacateInspectionLines.AnyAsync(l => l.VacateRequestId == id);
        if (!hasLines)
            return BadRequest(new { success = false, message = "Add at least one inspection line before submitting." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var firstStep = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Vacate")
            .OrderBy(s => s.StepOrder)
            .FirstOrDefaultAsync();
        if (firstStep == null)
            return BadRequest(new { success = false, message = "No approval sequence has been configured for Vacate. Please contact management." });

        vacateRequest.InspectionSubmittedAt = DateTime.UtcNow;
        vacateRequest.CurrentApprovalStepOrder = firstStep.StepOrder;
        vacateRequest.Status = "AwaitingApproval";
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"Vacate inspection for house {houseNumber} has been submitted and is awaiting review.",
                "property", "Vacate", vacateRequest.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of vacate inspection submission"); }

        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
            foreach (var mgr in managementUsers)
            {
                try { await _emailService.SendVacateInspectionSubmittedManagementEmailAsync(mgr.Email, mgr.FirstName, houseNumber, mgr.Id.ToString(), false); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate inspection submitted email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for vacate inspection submitted email"); }

        return Ok(new { success = true });
    }

    // GET /api/vacate/all
    [HttpGet("all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetAllVacateRequests(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? status = null,
        [FromQuery] Guid? flatId = null,
        [FromQuery] Guid? houseId = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? search = null)
    {
        var query = _context.VacateRequests.Where(v => !v.IsDeleted).AsQueryable();

        if (!string.IsNullOrEmpty(status))
            query = query.Where(v => v.Status == status);
        if (flatId.HasValue)
            query = query.Where(v => v.FlatId == flatId.Value);
        if (houseId.HasValue)
            query = query.Where(v => v.HouseId == houseId.Value);
        if (fromDate.HasValue)
            query = query.Where(v => v.CreatedAt >= fromDate.Value);
        if (toDate.HasValue)
            query = query.Where(v => v.CreatedAt <= toDate.Value.AddDays(1));

        // Free-text search — VacateRequest has no Tenant/House/Flat navigation properties (only scalar
        // TenantId/HouseId/FlatId), so each match is an EF-translatable correlated subquery (Any(...)),
        // which SQL executes as a semi-join/EXISTS — not a real .Include() join, since none is possible
        // here, but functionally equivalent for filtering purposes and safe against any row duplication
        // a chained inner .Join() could otherwise introduce. Same plain .Contains() convention as
        // PaymentController's search (no explicit .ToLower(), relying on default collation). VacateMonth/
        // VacateYear are deliberately NOT included — no existing convention in this codebase matches a
        // numeric/date field via free-text Contains; those are always separate exact-value filters.
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            query = query.Where(v =>
                _context.Tenants.IgnoreQueryFilters().Any(t => t.Id == v.TenantId && (t.FirstName.Contains(s) || t.LastName.Contains(s) || t.Email.Contains(s))) ||
                _context.Houses.Any(h => h.Id == v.HouseId && h.HouseNumber.Contains(s)) ||
                _context.Flats.Any(f => f.Id == v.FlatId && f.FlatName.Contains(s)) ||
                v.Status.Contains(s));
        }

        var total = await query.CountAsync();

        var pagedRequests = await query
            .OrderByDescending(v => v.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var houseIds = pagedRequests.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = pagedRequests.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantIds = pagedRequests.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var agentIds = pagedRequests
            .Where(v => v.AssignedAgentId.HasValue)
            .Select(v => v.AssignedAgentId!.Value)
            .Distinct().ToList();
        var agents = await _context.Agents
            .Where(a => agentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => $"{a.FirstName} {a.LastName}");

        var vacateIds = pagedRequests.Select(v => v.Id).ToList();
        var unreadCounts = await _context.VacateMessages
            .Where(m => vacateIds.Contains(m.VacateRequestId)
                     && m.SenderRole == "Tenant"
                     && !m.IsReadByManagement)
            .GroupBy(m => m.VacateRequestId)
            .Select(g => new { VacateRequestId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.VacateRequestId, g => g.Count);

        var data = pagedRequests.Select(v => new
        {
            v.Id,
            v.Status,
            v.VacateMonth,
            v.VacateYear,
            v.SitDeposit,
            HouseNumber = houses.GetValueOrDefault(v.HouseId, "-"),
            FlatName = flats.GetValueOrDefault(v.FlatId, "-"),
            TenantName = tenants.GetValueOrDefault(v.TenantId, "-"),
            AssignedAgentName = v.AssignedAgentId.HasValue ? agents.GetValueOrDefault(v.AssignedAgentId.Value, "-") : null,
            v.CreatedAt,
            v.InspectionSubmittedAt,
            UnreadMessageCount = unreadCounts.GetValueOrDefault(v.Id, 0)
        }).ToList();

        var totals = new
        {
            TotalOpen = await _context.VacateRequests.CountAsync(v => !v.IsDeleted && v.Status == "Open"),
            TotalAwaitingApproval = await _context.VacateRequests.CountAsync(v => !v.IsDeleted && v.Status == "AwaitingApproval"),
            TotalApproved = await _context.VacateRequests.CountAsync(v => !v.IsDeleted && v.Status == "Approved")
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

    // GET /api/vacate/my-approval-queue
    [HttpGet("my-approval-queue")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetMyVacateApprovalQueue()
    {
        var adminId = GetCallerId();
        var myStepOrders = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Vacate" && s.ApproverId == adminId)
            .Select(s => s.StepOrder)
            .ToListAsync();

        var requests = await _context.VacateRequests
            .Where(v => !v.IsDeleted && v.CurrentApprovalStepOrder != null && myStepOrders.Contains(v.CurrentApprovalStepOrder.Value))
            .OrderBy(v => v.InspectionSubmittedAt)
            .ToListAsync();

        var houseIds = requests.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = requests.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantIds = requests.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var data = requests.Select(v => new
        {
            v.Id,
            HouseNumber = houses.GetValueOrDefault(v.HouseId, "-"),
            FlatName = flats.GetValueOrDefault(v.FlatId, "-"),
            TenantName = tenants.GetValueOrDefault(v.TenantId, "-"),
            v.VacateMonth,
            v.VacateYear,
            v.CurrentApprovalStepOrder,
            v.InspectionSubmittedAt
        }).ToList();

        return Ok(new { success = true, data });
    }

    // GET /api/vacate/my-approval-history
    [HttpGet("my-approval-history")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetMyVacateApprovalHistory([FromQuery] int limit = 500)
    {
        var adminId = GetCallerId();

        var actions = await _context.VacateApprovalActions
            .Where(a => a.ApproverId == adminId && (a.Decision == "Approved" || a.Decision == "Rejected"))
            .OrderByDescending(a => a.ActionedAt)
            .Take(Math.Clamp(limit, 1, 2000)).ToListAsync();

        var requestIds = actions.Select(a => a.VacateRequestId).Distinct().ToList();
        var requests = await _context.VacateRequests
            .Where(v => requestIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, v => v);

        var houseIds = requests.Values.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = requests.Values.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantIds = requests.Values.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var data = actions.Select(a =>
        {
            requests.TryGetValue(a.VacateRequestId, out var v);
            return new
            {
                a.Id,
                vacateRequestId = a.VacateRequestId,
                houseNumber = v != null ? houses.GetValueOrDefault(v.HouseId, "-") : "-",
                flatName = v != null ? flats.GetValueOrDefault(v.FlatId, "-") : "-",
                tenantName = v != null ? tenants.GetValueOrDefault(v.TenantId, "-") : "-",
                a.AttemptNumber,
                a.StepOrder,
                decision = a.Decision,
                notes = a.Notes,
                actionedAt = a.ActionedAt
            };
        }).ToList();

        return Ok(new { success = true, data });
    }

    // GET /api/vacate/{id}
    [HttpGet("{id:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetVacateRequestById(Guid id)
    {
        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
                .ThenInclude(l => l.Attachments)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var flat = await _context.Flats.FirstOrDefaultAsync(f => f.Id == vacateRequest.FlatId);
        var agent = vacateRequest.AssignedAgentId.HasValue
            ? await _context.Agents.FirstOrDefaultAsync(a => a.Id == vacateRequest.AssignedAgentId.Value)
            : null;

        var approvalActions = await _context.VacateApprovalActions
            .Where(a => a.VacateRequestId == id)
            .OrderBy(a => a.AttemptNumber)
            .ThenBy(a => a.StepOrder)
            .ToListAsync();

        var approverIds = approvalActions.Select(a => a.ApproverId).Distinct().ToList();
        var approvers = await ApproverLookup.GetNamesAsync(_context, approverIds);

        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.VacateRequestId == id && !s.IsVoided);

        var forfeitedAdvance = await _context.VacateForfeitedAdvances
            .FirstOrDefaultAsync(f => f.VacateRequestId == id && !f.IsVoided);

        var appeal = await _context.VacateAppeals
            .Include(a => a.Lines)
            .FirstOrDefaultAsync(a => a.VacateRequestId == id);
        var inspectionLinesById = vacateRequest.InspectionLines.ToDictionary(l => l.Id);

        return Ok(new
        {
            success = true,
            data = new
            {
                vacateRequest.Id,
                vacateRequest.Status,
                vacateRequest.NeedsResubmission,
                vacateRequest.ApprovalAttemptNumber,
                vacateRequest.VacateMonth,
                vacateRequest.VacateYear,
                vacateRequest.SitDeposit,
                vacateRequest.CurrentApprovalStepOrder,
                vacateRequest.InspectionAssignedAt,
                vacateRequest.InspectionSubmittedAt,
                vacateRequest.SettledAt,
                vacateRequest.FinalRemarks,
                vacateRequest.FinalRemarksAt,
                vacateRequest.ClosedAt,
                vacateRequest.ClosedByAdminId,
                tenantName = tenant != null ? $"{tenant.FirstName} {tenant.LastName}" : "-",
                houseNumber = house?.HouseNumber ?? "-",
                flatName = flat?.FlatName ?? "-",
                assignedAgentName = agent != null ? $"{agent.FirstName} {agent.LastName}" : null,
                inspectionLines = vacateRequest.InspectionLines
                    .OrderBy(l => l.LineOrder)
                    .Select(l => new
                    {
                        l.Id,
                        l.Description,
                        l.AssessedAmount,
                        l.LineOrder,
                        l.CreatedAt,
                        attachments = l.Attachments.Select(a => new
                        {
                            a.FilePath,
                            a.FileType,
                            a.FileSizeBytes,
                            a.UploadedAt
                        })
                    }),
                approvalHistory = approvalActions.Select(a => new
                {
                    a.AttemptNumber,
                    a.StepOrder,
                    a.Decision,
                    a.Notes,
                    approverName = approvers.TryGetValue(a.ApproverId, out var name) ? name : a.ApproverId.ToString(),
                    a.ActionedAt
                }),
                settlement = settlement == null ? null : (object)new
                {
                    settlement.Id,
                    settlement.Direction,
                    settlement.Amount,
                    settlement.Description,
                    settlement.PaidAt
                },
                forfeitedAdvance = forfeitedAdvance == null ? null : (object)new
                {
                    forfeitedAdvance.TotalAdvanceAmount,
                    forfeitedAdvance.AmountAppliedToDamages,
                    forfeitedAdvance.AmountForfeitedUnused
                },
                appeal = appeal == null ? null : (object)new
                {
                    appeal.SubmittedAt,
                    appeal.Outcome,
                    appeal.ResolvedAt,
                    appeal.Response,
                    lines = appeal.Lines
                        .Select(l => new { l, line = inspectionLinesById.GetValueOrDefault(l.VacateInspectionLineId) })
                        .OrderBy(x => x.line?.LineOrder)
                        .Select(x => new
                        {
                            inspectionLineId = x.l.VacateInspectionLineId,
                            x.l.Reason,
                            description = x.line?.Description,
                            assessedAmount = x.line?.AssessedAmount,
                            lineOrder = x.line?.LineOrder
                        })
                }
            }
        });
    }

    // GET /api/vacate/tenant/{id}
    [HttpGet("tenant/{id:guid}")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetTenantVacateRequest(Guid id)
    {
        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
                .ThenInclude(l => l.Attachments)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.TenantId != GetCallerId())
            return Forbid();

        // Tenant self-service view: closes the same cross-cycle gap fixed for Complaints/Rewards — a
        // TenantId match alone isn't enough, since the same Tenant.Id can be revived across multiple
        // tenancy cycles. A vacate request from a prior, unrelated tenancy must not be viewable via
        // this endpoint even though the TenantId still matches.
        var callerTenant = await _context.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == GetCallerId());
        if (callerTenant == null || vacateRequest.TenancyCycle != callerTenant.TenancyCycle)
            return Forbid();

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var flat = await _context.Flats.FirstOrDefaultAsync(f => f.Id == vacateRequest.FlatId);
        var agent = vacateRequest.AssignedAgentId.HasValue
            ? await _context.Agents.FirstOrDefaultAsync(a => a.Id == vacateRequest.AssignedAgentId.Value)
            : null;

        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.VacateRequestId == id && !s.IsVoided);

        var forfeitedAdvance = await _context.VacateForfeitedAdvances
            .FirstOrDefaultAsync(f => f.VacateRequestId == id && !f.IsVoided);

        var existingAppeal = await _context.VacateAppeals
            .Include(a => a.Lines)
            .FirstOrDefaultAsync(a => a.VacateRequestId == id);

        // Management replies the tenant has not opened yet (cleared when the tenant opens the messages).
        var unreadForTenant = await _context.VacateMessages
            .CountAsync(m => m.VacateRequestId == id && m.SenderRole == "Management" && !m.IsReadByTenant);

        return Ok(new
        {
            success = true,
            data = new
            {
                id = vacateRequest.Id,
                unreadForTenant,
                status = vacateRequest.Status,
                vacateMonth = vacateRequest.VacateMonth,
                vacateYear = vacateRequest.VacateYear,
                sitDeposit = vacateRequest.SitDeposit,
                inspectionAssignedAt = vacateRequest.InspectionAssignedAt,
                inspectionSubmittedAt = vacateRequest.InspectionSubmittedAt,
                settledAt = vacateRequest.SettledAt,
                finalRemarks = vacateRequest.FinalRemarks,
                finalRemarksAt = vacateRequest.FinalRemarksAt,
                closedAt = vacateRequest.ClosedAt,
                houseNumber = house?.HouseNumber ?? "-",
                flatName = flat?.FlatName ?? "-",
                assignedAgentName = agent != null ? $"{agent.FirstName} {agent.LastName}" : null,
                assignedAgentPhone = agent?.PhoneNumber,
                assignedAgentAgency = agent?.AgencyName,
                inspectionLines = vacateRequest.InspectionLines
                    .OrderBy(l => l.LineOrder)
                    .Select(l => new
                    {
                        id = l.Id,
                        description = l.Description,
                        assessedAmount = l.AssessedAmount,
                        lineOrder = l.LineOrder,
                        attachments = l.Attachments.Select(a => new
                        {
                            filePath = a.FilePath,
                            fileType = a.FileType,
                            uploadedAt = a.UploadedAt
                        })
                    }),
                settlement = settlement == null ? null : (object)new
                {
                    settlement.Id,
                    settlement.Direction,
                    settlement.Amount,
                    settlement.Description,
                    settlement.PaidAt
                },
                forfeitedAdvance = forfeitedAdvance == null ? null : (object)new
                {
                    forfeitedAdvance.TotalAdvanceAmount,
                    forfeitedAdvance.AmountAppliedToDamages,
                    forfeitedAdvance.AmountForfeitedUnused
                },
                hasAppealed = existingAppeal != null,
                appealLines = existingAppeal == null ? null : existingAppeal.Lines.Select(l => new
                {
                    l.VacateInspectionLineId,
                    l.Reason
                }),
                // null outcome = appeal still pending; "Denied" = reviewed and the original settlement stands
                appealOutcome = existingAppeal?.Outcome,
                appealResolvedAt = existingAppeal?.ResolvedAt,
                appealResponse = existingAppeal?.Response
            }
        });
    }

    // POST /api/vacate/{id}/appeal
    [HttpPost("{id:guid}/appeal")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> SubmitVacateAppeal(Guid id, [FromBody] VacateAppealSubmitDto dto)
    {
        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.TenantId != GetCallerId())
            return Forbid();

        if (vacateRequest.Status != "Approved")
            return BadRequest(new { success = false, message = "You can only appeal an approved settlement." });

        if (await _context.VacateAppeals.AnyAsync(a => a.VacateRequestId == id))
            return BadRequest(new { success = false, message = "You have already submitted an appeal for this request." });

        // An appeal is for amounts not yet paid. Once the settlement is paid the matter is closed (26 Dec 2026).
        if (await _context.VacateSettlements.AnyAsync(s => s.VacateRequestId == id && !s.IsVoided && s.PaidAt != null))
            return BadRequest(new { success = false, message = "This settlement has already been paid, so it can no longer be appealed." });

        if (dto.Lines == null || !dto.Lines.Any())
            return BadRequest(new { success = false, message = "Select at least one line to appeal." });

        var validLineIds = vacateRequest.InspectionLines.Select(l => l.Id).ToHashSet();
        var invalidLine = dto.Lines.FirstOrDefault(l => !validLineIds.Contains(l.LineId));
        if (invalidLine != null)
            return BadRequest(new { success = false, message = "One or more selected lines do not belong to this request." });

        var appeal = new VacateAppeal
        {
            VacateRequestId = id,
            SubmittedAt = DateTime.UtcNow
        };
        foreach (var entry in dto.Lines)
        {
            appeal.Lines.Add(new VacateAppealLine
            {
                VacateAppealId = appeal.Id,
                VacateInspectionLineId = entry.LineId,
                Reason = entry.Reason
            });
        }
        _context.VacateAppeals.Add(appeal);

        vacateRequest.Status = "UnderAppeal";
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"Tenant has appealed the vacate settlement for house {houseNumber}.",
                "property", "Vacate", vacateRequest.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of vacate appeal"); }

        try
        {
            var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
            var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
            foreach (var mgr in managementUsers)
            {
                try { await _emailService.SendVacateAppealManagementEmailAsync(mgr.Email, mgr.FirstName, houseNumber, mgr.Id.ToString(), false); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send appeal email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for vacate appeal email"); }

        return Ok(new { success = true, message = "Your appeal has been submitted and management has been notified." });
    }

    // GET /api/vacate/landlord/my-requests
    [HttpGet("landlord/my-requests")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordVacateRequests()
    {
        var callerId = GetCallerId();

        var requests = await _context.VacateRequests
            .Include(v => v.InspectionLines)
            .Where(v => v.LandlordId == callerId && !v.IsDeleted)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync();

        var houseIds = requests.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = requests.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantIds = requests.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var agentIds = requests
            .Where(v => v.AssignedAgentId.HasValue)
            .Select(v => v.AssignedAgentId!.Value)
            .Distinct().ToList();
        var agents = await _context.Agents
            .Where(a => agentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => $"{a.FirstName} {a.LastName}");

        var data = requests.Select(v => new
        {
            id = v.Id,
            status = v.Status,
            vacateMonth = v.VacateMonth,
            vacateYear = v.VacateYear,
            inspectionSubmittedAt = v.InspectionSubmittedAt,
            settledAt = v.SettledAt,
            finalRemarks = v.FinalRemarks,
            finalRemarksAt = v.FinalRemarksAt,
            houseNumber = houses.GetValueOrDefault(v.HouseId, "-"),
            flatName = flats.GetValueOrDefault(v.FlatId, "-"),
            tenantName = tenants.GetValueOrDefault(v.TenantId, "-"),
            assignedAgentName = v.AssignedAgentId.HasValue ? agents.GetValueOrDefault(v.AssignedAgentId.Value, "-") : null,
            inspectionLineCount = v.InspectionLines.Count
        }).ToList();

        return Ok(new { success = true, data });
    }

    // GET /api/vacate/landlord/{id}
    [HttpGet("landlord/{id:guid}")]
    [Authorize(Roles = "Landlord")]
    public async Task<IActionResult> GetLandlordVacateRequest(Guid id)
    {
        var callerId = GetCallerId();

        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
                .ThenInclude(l => l.Attachments)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.LandlordId != callerId)
            return Forbid();

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var flat = await _context.Flats.FirstOrDefaultAsync(f => f.Id == vacateRequest.FlatId);
        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        var agent = vacateRequest.AssignedAgentId.HasValue
            ? await _context.Agents.FirstOrDefaultAsync(a => a.Id == vacateRequest.AssignedAgentId.Value)
            : null;

        return Ok(new
        {
            success = true,
            data = new
            {
                id = vacateRequest.Id,
                status = vacateRequest.Status,
                vacateMonth = vacateRequest.VacateMonth,
                vacateYear = vacateRequest.VacateYear,
                createdAt = vacateRequest.CreatedAt,
                inspectionAssignedAt = vacateRequest.InspectionAssignedAt,
                inspectionSubmittedAt = vacateRequest.InspectionSubmittedAt,
                settledAt = vacateRequest.SettledAt,
                finalRemarks = vacateRequest.FinalRemarks,
                finalRemarksAt = vacateRequest.FinalRemarksAt,
                houseNumber = house?.HouseNumber ?? "-",
                flatName = flat?.FlatName ?? "-",
                tenantName = tenant != null ? $"{tenant.FirstName} {tenant.LastName}" : "-",
                assignedAgentName = agent != null ? $"{agent.FirstName} {agent.LastName}" : null,
                inspectionLineCount = vacateRequest.InspectionLines.Count,
                // Landlord sees what was found (description + photos) once the inspection is
                // submitted, but never the assessed amounts.
                inspectionLines = vacateRequest.InspectionSubmittedAt == null
                    ? new List<object>()
                    : vacateRequest.InspectionLines
                        .OrderBy(l => l.LineOrder)
                        .Select(l => (object)new
                        {
                            l.Id,
                            l.Description,
                            l.LineOrder,
                            attachments = l.Attachments
                                .OrderBy(a => a.UploadedAt)
                                .Select(a => new { a.Id, a.FilePath, a.FileType })
                        }).ToList()
            }
        });
    }

    // PATCH /api/vacate/{id}/approval-action
    [HttpPatch("{id:guid}/approval-action")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> VacateApprovalAction(Guid id, [FromBody] VacateApprovalActionDto dto)
    {
        var callerId = GetCallerId();

        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var steps = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Vacate")
            .OrderBy(s => s.StepOrder)
            .ToListAsync();
        var currentStep = steps.FirstOrDefault(s => s.StepOrder == vacateRequest.CurrentApprovalStepOrder);

        if (currentStep == null)
            return BadRequest(new { success = false, message = "This request is not currently awaiting approval." });

        if (currentStep.ApproverId != callerId)
            return Forbid();

        if (dto.Approved && dto.LineAmounts != null)
        {
            foreach (var entry in dto.LineAmounts)
            {
                var line = vacateRequest.InspectionLines.FirstOrDefault(l => l.Id == entry.LineId);
                if (line != null)
                    line.AssessedAmount = entry.Amount;
            }
        }

        _context.VacateApprovalActions.Add(new VacateApprovalAction
        {
            Id = Guid.NewGuid(),
            VacateRequestId = id,
            AttemptNumber = vacateRequest.ApprovalAttemptNumber,
            StepOrder = currentStep.StepOrder,
            ApproverId = callerId,
            Decision = dto.Approved ? "Approved" : "Rejected",
            Notes = dto.Notes,
            ActionedAt = DateTime.UtcNow
        });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        if (!dto.Approved)
        {
            if (string.IsNullOrWhiteSpace(dto.Notes))
                return BadRequest(new { success = false, message = "Rejection notes are required." });

            vacateRequest.CurrentApprovalStepOrder = null;
            vacateRequest.Status = "Rejected";
            vacateRequest.NeedsResubmission = true;
            vacateRequest.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                    $"Vacate request for house {houseNumber} was rejected at step {currentStep.StepOrder}.",
                    "property", "Vacate", vacateRequest.Id.ToString());
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of vacate approval rejection"); }

            try
            {
                var superAdmins = await _context.SuperAdmins.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var adminUsers = await _context.AdminUsers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var managers = await _context.Managers.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var secretaries = await _context.Secretaries.Select(u => new { u.Id, u.Email, u.FirstName }).ToListAsync();
                var managementUsers = superAdmins.Concat(adminUsers).Concat(managers).Concat(secretaries).ToList();
                foreach (var mgr in managementUsers)
                {
                    try { await _emailService.SendVacateRejectedManagementEmailAsync(mgr.Email, mgr.FirstName, houseNumber, dto.Notes, mgr.Id.ToString(), false); }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send rejection email to {Email}", ShmsBackend.Api.Common.LogMask.Email(mgr.Email)); }
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to query management users for vacate rejection email"); }

            return Ok(new { success = true, message = "Rejected. Management may edit and resubmit, or issue final remarks to close this request." });
        }

        // Approved — advance to next step or complete the sequence
        var nextStep = steps.FirstOrDefault(s => s.StepOrder > currentStep.StepOrder);
        await _context.SaveChangesAsync();

        if (nextStep != null)
        {
            vacateRequest.CurrentApprovalStepOrder = nextStep.StepOrder;
            vacateRequest.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            try { await _notificationService.SendToUserAsync(nextStep.ApproverId.ToString(), $"Vacate request for house {houseNumber} requires your approval (step {nextStep.StepOrder}).", "property", "Vacate", vacateRequest.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify next approver of vacate step"); }

            var nextApprover = await ApproverLookup.GetContactAsync(_context, nextStep.ApproverId);
            if (nextApprover != null)
            {
                try { await _emailService.SendApprovalStepEmailAsync(nextApprover.Email, nextApprover.FirstName, $"Vacate — {houseNumber}", nextStep.StepOrder, nextApprover.Id.ToString(), nextApprover.IsPortalUser); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send approval-step email to next vacate approver"); }
            }

            return Ok(new { success = true, message = "Approved. Advanced to the next approval step." });
        }
        else
        {
            vacateRequest.CurrentApprovalStepOrder = null;
            vacateRequest.Status = "AwaitingFinalRemarks";
            vacateRequest.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return Ok(new { success = true, message = "Internal approval complete. Awaiting management final remarks before settlement is calculated." });
        }
    }

    // PATCH /api/vacate/{id}/resubmit
    [HttpPatch("{id:guid}/resubmit")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> ResubmitVacateRequest(Guid id, [FromBody] VacateResubmitDto dto)
    {
        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var isRejectedPendingResubmission = vacateRequest.Status == "Rejected" && vacateRequest.NeedsResubmission;
        var isUnderAppeal = vacateRequest.Status == "UnderAppeal";
        if (!isRejectedPendingResubmission && !isUnderAppeal)
            return BadRequest(new { success = false, message = "This request is not pending resubmission or appeal review." });

        if (dto.LineAmounts != null)
        {
            foreach (var entry in dto.LineAmounts)
            {
                var line = vacateRequest.InspectionLines.FirstOrDefault(l => l.Id == entry.LineId);
                if (line != null)
                    line.AssessedAmount = entry.Amount;
            }
        }

        vacateRequest.ApprovalAttemptNumber += 1;

        var firstStep = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Vacate")
            .OrderBy(s => s.StepOrder)
            .FirstOrDefaultAsync();
        if (firstStep == null)
            return BadRequest(new { success = false, message = "No approval sequence has been configured for Vacate. Please contact management." });

        // Resubmitting out of an appeal supersedes it — record that (no staff decision, so no
        // ResolvedByAdminId/Response). Requests without an unresolved appeal row are left alone.
        var unresolvedAppeal = await _context.VacateAppeals
            .FirstOrDefaultAsync(a => a.VacateRequestId == id && a.Outcome == null);
        if (unresolvedAppeal != null)
        {
            unresolvedAppeal.Outcome = "Resubmitted";
            unresolvedAppeal.ResolvedAt = DateTime.UtcNow;
        }

        vacateRequest.CurrentApprovalStepOrder = firstStep.StepOrder;
        vacateRequest.NeedsResubmission = false;
        vacateRequest.Status = "AwaitingApproval";
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        try { await _notificationService.SendToUserAsync(firstStep.ApproverId.ToString(), $"Vacate request for house {houseNumber} has been resubmitted and requires your approval (step {firstStep.StepOrder}).", "property", "Vacate", vacateRequest.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify first approver of vacate resubmission"); }

        var firstApprover = await ApproverLookup.GetContactAsync(_context, firstStep.ApproverId);
        if (firstApprover != null)
        {
            try { await _emailService.SendApprovalStepEmailAsync(firstApprover.Email, firstApprover.FirstName, $"Vacate — {houseNumber}", firstStep.StepOrder, firstApprover.Id.ToString(), firstApprover.IsPortalUser); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send approval-step email to first vacate approver on resubmission"); }
        }

        return Ok(new { success = true, data = new { vacateRequest.ApprovalAttemptNumber } });
    }

    // PATCH /api/vacate/{id}/deny-appeal
    [HttpPatch("{id:guid}/deny-appeal")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> DenyVacateAppeal(Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] VacateAppealDenyDto? dto)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.Status != "UnderAppeal")
            return BadRequest(new { success = false, message = "This request is not currently under appeal." });

        var appeal = await _context.VacateAppeals.FirstOrDefaultAsync(a => a.VacateRequestId == id);
        if (appeal == null)
            return BadRequest(new { success = false, message = "No appeal was found for this request." });

        var response = string.IsNullOrWhiteSpace(dto?.Response) ? null : dto!.Response!.Trim();
        if (response != null && response.Length > 1000)
            return BadRequest(new { success = false, message = "Response must be 1000 characters or fewer." });

        var now = DateTime.UtcNow;

        // Denial restores the request to its approved state as-is: the existing settlement, forfeiture
        // records and FinalRemarks are deliberately left untouched.
        appeal.Outcome = "Denied";
        appeal.ResolvedAt = now;
        appeal.ResolvedByAdminId = GetCallerId();
        appeal.Response = response;

        vacateRequest.Status = "Approved";
        vacateRequest.UpdatedAt = now;
        await _context.SaveChangesAsync();

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        if (tenant != null)
        {
            var notificationText = $"Your appeal on your vacate request for house {houseNumber} has been reviewed and denied. The original settlement stands."
                + (response != null ? $" Management response: {response}" : "");
            try { await _notificationService.SendToUserAsync(vacateRequest.TenantId.ToString(), notificationText, "property", "Vacate", vacateRequest.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of vacate appeal denial"); }

            try { await _emailService.SendVacateAppealDeniedTenantEmailAsync(tenant.Email, tenant.FirstName, houseNumber, response, tenant.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate appeal denied email to tenant"); }
        }

        return Ok(new
        {
            success = true,
            message = "Appeal denied. The original settlement stands.",
            data = new
            {
                vacateRequest.Id,
                vacateRequest.Status,
                appeal = new
                {
                    appeal.Outcome,
                    appeal.ResolvedAt,
                    appeal.ResolvedByAdminId,
                    appeal.Response
                }
            }
        });
    }

    // PATCH /api/vacate/{id}/final-remarks
    [HttpPatch("{id:guid}/final-remarks")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> IssueFinalRemarks(Guid id, [FromBody] VacateFinalRemarksDto dto)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);

        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.Status != "Rejected" && vacateRequest.Status != "AwaitingFinalRemarks")
            return BadRequest(new { success = false, message = "Final remarks cannot be issued for this request's current status." });

        if (dto.Outcome != "Approved" && dto.Outcome != "Rejected")
            return BadRequest(new { success = false, message = "Outcome must be 'Approved' or 'Rejected'." });

        if (vacateRequest.Status == "AwaitingFinalRemarks" && dto.Outcome != "Approved")
            return BadRequest(new { success = false, message = "Outcome must be 'Approved' when internal approval succeeded, or 'Rejected' when closing out a rejected request." });

        if (vacateRequest.Status == "Rejected" && dto.Outcome != "Rejected")
            return BadRequest(new { success = false, message = "Outcome must be 'Approved' when internal approval succeeded, or 'Rejected' when closing out a rejected request." });

        // Re-approval after an appeal must not void a settlement that already has money on it: already paid
        // (tenant paid / refund paid), M-Pesa saying a prompt was paid, a success callback held for confirmation,
        // or a prompt that can still be paid on the phone. A prompt nobody answered stops blocking once it has
        // expired and M-Pesa has really said it has nothing (AttemptStatuses.BlocksNewPrompt); the accountants are told below, and any money that still arrives
        // for the voided settlement is never applied and is flagged to them by the callback.
        // Checked before anything is saved so a refusal leaves the request exactly as it was.
        var unansweredOnPrior = new List<string>();
        if (dto.Outcome == "Approved")
        {
            var (_, liveSince, askedSince) = ShmsBackend.Api.Services.Payment.AttemptStatuses.BlocksNewPromptSql(DateTime.UtcNow);
            var hasPaymentOnPrior = await _context.VacateSettlements
                .Where(s => s.VacateRequestId == id && !s.IsVoided)
                .AnyAsync(s => s.PaidAt != null
                    || _context.VacateCheckoutAttempts.Any(a => a.VacateSettlementId == s.Id && a.ProcessedAt == null
                        && (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.PaidAtMpesa
                            || (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed && a.ResultDesc == ShmsBackend.Api.Services.Payment.CallbackLogMarks.Held)
                            || ((a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing || a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed) && (a.CreatedAt > liveSince || (a.CreatedAt > askedSince && (a.ResultDesc == null || a.ResultDesc != ShmsBackend.Api.Services.Payment.CallbackLogMarks.NoAnswer)))))));

            if (hasPaymentOnPrior)
                return BadRequest(new { success = false, message = "This vacate request's existing settlement already has a payment completed or in progress. Resolve it manually before re-approving." });

            unansweredOnPrior = await _context.VacateCheckoutAttempts
                .Where(a => a.VacateSettlement!.VacateRequestId == id && !a.VacateSettlement.IsVoided && a.ProcessedAt == null
                    && (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing || a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed))
                .Select(a => a.CheckoutRequestId).ToListAsync();
        }

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        vacateRequest.FinalRemarks = dto.Remarks;
        vacateRequest.FinalRemarksAt = DateTime.UtcNow;
        vacateRequest.FinalRemarksByAdminId = GetCallerId();
        vacateRequest.Status = dto.Outcome;
        vacateRequest.NeedsResubmission = false;
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        if (dto.Outcome == "Approved")
        {
            // Re-approval after an appeal: void the earlier settlement and forfeiture records (same as
            // CancelRequest does) so only the recalculated ones stay live. Saved together with the new
            // settlement by CalculateVacateSettlementAsync's SaveChangesAsync.
            var priorSettlements = await _context.VacateSettlements
                .Where(s => s.VacateRequestId == id && !s.IsVoided)
                .ToListAsync();
            foreach (var s in priorSettlements)
                s.IsVoided = true;

            var priorForfeited = await _context.VacateForfeitedAdvances
                .Where(f => f.VacateRequestId == id && !f.IsVoided)
                .ToListAsync();
            foreach (var f in priorForfeited)
                f.IsVoided = true;

            var settlementResult = await _paymentService.CalculateVacateSettlementAsync(vacateRequest.Id);

            // The voided settlement had prompts M-Pesa never answered. They can no longer be paid, but tell the accountants
            // so that a late payment for one of them is expected and checked (the callback will not apply it).
            if (unansweredOnPrior.Count > 0)
            {
                try
                {
                    await _notificationService.SendToRolesAsync(
                        new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Manager, NotificationAudience.Accountant },
                        $"The vacate request for house {houseNumber} was re-approved while its earlier settlement had {unansweredOnPrior.Count} M-Pesa prompt(s) that M-Pesa never answered. They have expired and can no longer be paid. If money for one of them still arrives, it will not be applied and will be flagged for you to check. CheckoutRequestId: {string.Join(", ", unansweredOnPrior)}",
                        "payment");
                }
                catch (Exception ex) { _logger.LogError(ex, "Failed to tell the accountants about unanswered prompts on a re-approved vacate"); }
            }

            var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
            if (tenant != null)
            {
                try { await _notificationService.SendToUserAsync(vacateRequest.TenantId.ToString(), $"Your vacate request for house {houseNumber} has been approved. Settlement is ready for review.", "property", "Vacate", vacateRequest.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of vacate approval"); }

                try { await _emailService.SendVacateApprovedTenantEmailAsync(tenant.Email, tenant.FirstName, houseNumber, tenant.Id.ToString(), true); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate approved email to tenant"); }
            }

            return Ok(new
            {
                success = true,
                message = "Approved. Settlement has been calculated.",
                data = new
                {
                    settlementResult.Direction,
                    settlementResult.FinalAmount,
                    settlementResult.TotalDamages,
                    settlementResult.AdvanceApplied,
                    settlementResult.AdvanceForfeited,
                    settlementResult.DepositApplied,
                    settlementResult.DepositRefunded
                }
            });
        }
        else
        {
            var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
            if (tenant != null)
            {
                try { await _notificationService.SendToUserAsync(vacateRequest.TenantId.ToString(), $"Your vacate request for house {houseNumber} has been closed. See final remarks in your portal.", "property", "Vacate", vacateRequest.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of vacate final rejection"); }

                try { await _emailService.SendVacateFinalRejectionTenantEmailAsync(tenant.Email, tenant.FirstName, houseNumber, dto.Remarks, tenant.Id.ToString(), true); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate final rejection email to tenant"); }
            }

            return Ok(new { success = true, message = "Vacate request has been closed with final remarks." });
        }
    }

    // POST /api/vacate/settlement/{settlementId}/pay
    [HttpPost("settlement/{settlementId:guid}/pay")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Tenant")]
    public async Task<IActionResult> PayVacateSettlement(Guid settlementId, [FromBody] VacateSettlementPayDto dto)
    {
        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.Id == settlementId && !s.IsVoided);

        if (settlement == null)
            return NotFound(new { success = false, message = "Settlement not found." });

        if (settlement.Direction != "TenantOwes")
            return BadRequest(new { success = false, message = "This settlement does not require payment." });

        if (settlement.PaidAt != null)
            return BadRequest(new { success = false, message = "This settlement has already been paid." });

        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (callerRole == "Tenant" && settlement.TenantId != GetCallerId())
            return Forbid();

        // One payment at a time per tenant, and no second prompt while M-Pesa has not finally answered the first.
        // A double click or a second staff member must not charge the tenant twice for the same settlement.
        using var tenantLock = await ShmsBackend.Api.Helpers.TenantPaymentLock.AcquireAsync(settlement.TenantId);
        await _context.Entry(settlement).ReloadAsync();
        if (settlement.PaidAt != null || settlement.IsVoided)
            return BadRequest(new { success = false, message = "This settlement has already been paid." });
        // Same rule as rent: a sign of payment blocks for the whole window, an unanswered prompt only while it can still be paid.
        var (openSince, liveSince, askedSince) = ShmsBackend.Api.Services.Payment.AttemptStatuses.BlocksNewPromptSql(DateTime.UtcNow);
        var openAttempt = await _context.VacateCheckoutAttempts.AnyAsync(a => a.VacateSettlementId == settlementId
            && a.ProcessedAt == null && a.CreatedAt > openSince
            && (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.PaidAtMpesa
                || (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed && a.ResultDesc == ShmsBackend.Api.Services.Payment.CallbackLogMarks.Held)
                || ((a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing || a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed) && (a.CreatedAt > liveSince || (a.CreatedAt > askedSince && (a.ResultDesc == null || a.ResultDesc != ShmsBackend.Api.Services.Payment.CallbackLogMarks.NoAnswer))))));
        if (openAttempt)
            return BadRequest(new { success = false, stillConfirming = true, message = "A payment for this settlement is still being confirmed with M-Pesa. Do not send another prompt. Check Reconciliation if it stays unresolved." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == settlement.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var reference = $"VAC-{settlementId.ToString().Substring(0, 8).ToUpper()}";
        var settlementServiceCharge = await ServiceChargeLookup.ForRentAsync(_context, settlement.Amount);

        STKPushResponse stkResponse;
        try
        {
            stkResponse = await _mpesaService.InitiateSTKPushAsync(new STKPushRequest
            {
                PhoneNumber = dto.PhoneNumber,
                Amount = settlement.Amount + settlementServiceCharge,   // settlement + platform service charge
                AccountReference = reference,
                TransactionDesc = $"Vacate Settlement — {houseNumber}"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "STK push failed for vacate settlement {SettlementId}", settlementId);
            return BadRequest(new { success = false, message = ex.Message });
        }

        _context.VacateCheckoutAttempts.Add(new VacateCheckoutAttempt
        {
            VacateSettlementId = settlementId,
            ServiceChargeAmount = settlementServiceCharge,
            CheckoutRequestId = stkResponse.CheckoutRequestID,
            AttemptStatus = "Processing",
            InitiatedByUserId = callerRole == "Tenant" ? null : GetCallerId()
        });
        await _context.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            message = "Payment initiated. Please check your phone.",
            data = new
            {
                settlementId,
                checkoutRequestId = stkResponse.CheckoutRequestID,
                amount = settlement.Amount
            }
        });
    }

    // POST /api/vacate/settlement/mark-timeout/{checkoutRequestId}
    [HttpPost("settlement/mark-timeout/{checkoutRequestId}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Tenant")]
    public async Task<IActionResult> MarkVacateSettlementTimeout(string checkoutRequestId)
    {
        var attempt = await _context.VacateCheckoutAttempts
            .Include(a => a.VacateSettlement)
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

        if (attempt == null)
            return NotFound(new { success = false, message = "Checkout attempt not found." });

        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (callerRole == "Tenant" && attempt.VacateSettlement?.TenantId != GetCallerId())
            return Forbid();

        // ProcessedAt stays null — reserved for a real M-Pesa callback, which may still arrive and must be
        // applied (see PaymentService.ProcessCallbackAsync's vacate branch). Status-only guard so a repeat
        // give-up call doesn't overwrite a real result.
        if (attempt.ProcessedAt == null && attempt.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing)
        {
            // The screen stopped waiting. That is NOT a failure: M-Pesa has not answered and the payer may still have paid.
            attempt.AttemptStatus = ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed;
            attempt.ResultDesc = "Still confirming with M-Pesa (the screen stopped waiting)";
            await _context.SaveChangesAsync();
        }

        return Ok(new { success = true, attemptStatus = attempt.AttemptStatus });
    }

    // GET /api/vacate/settlement/checkout-status/{checkoutRequestId}
    [HttpGet("settlement/checkout-status/{checkoutRequestId}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Tenant")]
    public async Task<IActionResult> GetVacateSettlementCheckoutStatus(string checkoutRequestId)
    {
        var attempt = await _context.VacateCheckoutAttempts
            .Include(a => a.VacateSettlement)
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        var forStaff = callerRole != "Tenant";
        var now = DateTime.UtcNow;

        if (attempt == null)
            return Ok(new { success = true, data = new { attemptStatus = "Processing",
                outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View("Processing", null, now, now, null, forStaff) } });

        if (callerRole == "Tenant" && attempt.VacateSettlement?.TenantId != GetCallerId())
            return Forbid();

        var outcome = ShmsBackend.Api.Services.Payment.PaymentAttemptOutcome.View(attempt.AttemptStatus, attempt.ResultCode,
            attempt.CreatedAt, now, attempt.MpesaReceiptNumber, forStaff, attempt.ResultDesc);

        return Ok(new
        {
            success = true,
            data = new
            {
                attemptStatus = attempt.AttemptStatus,
                resultCode = attempt.ResultCode,
                resultDesc = attempt.ResultDesc,
                settlementId = attempt.VacateSettlementId,
                paidAt = attempt.VacateSettlement?.PaidAt,
                outcome
            }
        });
    }

    // GET /api/vacate/refunds/all
    [HttpGet("refunds/all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetAllRefunds(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] Guid? tenantId = null,
        [FromQuery] int? month = null,
        [FromQuery] int? year = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? search = null,
        [FromQuery] Guid? flatId = null,
        [FromQuery] Guid? houseId = null,
        [FromQuery] string? status = null)   // Paid | Pending
    {
        var query = _context.VacateSettlements
            .Where(s => s.Direction == "ManagementOwes" && !s.IsVoided)
            .AsQueryable();

        if (string.Equals(status, "Paid", StringComparison.OrdinalIgnoreCase)) query = query.Where(s => s.PaidAt != null);
        else if (string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase)) query = query.Where(s => s.PaidAt == null);

        if (tenantId.HasValue) query = query.Where(s => s.TenantId == tenantId.Value);
        if (houseId.HasValue) query = query.Where(s => s.HouseId == houseId.Value);
        if (flatId.HasValue) query = query.Where(s => s.FlatId == flatId.Value);
        if (month.HasValue) query = query.Where(s => s.CreatedAt.Month == month.Value);
        if (year.HasValue) query = query.Where(s => s.CreatedAt.Year == year.Value);
        if (fromDate.HasValue) query = query.Where(s => s.CreatedAt >= fromDate.Value);
        if (toDate.HasValue) query = query.Where(s => s.CreatedAt.Date <= toDate.Value.Date);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            // VacateSettlement has scalar TenantId/HouseId only (no nav properties), so
            // Tenant/House name matches use correlated Any() subqueries, same pattern as
            // Vacate/Complaints search. There is no real Status column on this entity —
            // Paid/Refundable is a label derived from PaidAt elsewhere (e.g. RefundReportBuilder),
            // so we match that same derived label here rather than inventing a column.
            query = query.Where(x =>
                _context.Tenants.IgnoreQueryFilters().Any(t => t.Id == x.TenantId &&
                    (t.FirstName.Contains(s) || t.LastName.Contains(s) || t.Email.Contains(s))) ||
                _context.Houses.Any(h => h.Id == x.HouseId && h.HouseNumber.Contains(s)) ||
                (x.Description != null && x.Description.Contains(s)) ||
                (x.PaidAt != null && "Paid".Contains(s)) ||
                (x.PaidAt == null && "Refundable".Contains(s)));
        }

        var paidAmount = await query.Where(s => s.PaidAt != null).SumAsync(s => (decimal?)s.Amount) ?? 0m;
        var pendingAmount = await query.Where(s => s.PaidAt == null).SumAsync(s => (decimal?)s.Amount) ?? 0m;
        var paidCount = await query.CountAsync(s => s.PaidAt != null);
        var pendingCount = await query.CountAsync(s => s.PaidAt == null);

        var total = await query.CountAsync();
        var paged = await query.OrderByDescending(s => s.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();

        var tenantIds = paged.Select(s => s.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var houseIds = paged.Select(s => s.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIds = paged.Select(s => s.FlatId).Distinct().ToList();
        var flats = await _context.Flats
            .Where(f => flatIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.FlatName);

        var tenantContacts = await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => new { t.PhoneNumber, t.Email });
        var tenantVacatedIds = (await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id) && t.IsDeleted)
            .Select(t => t.Id).ToListAsync()).ToHashSet();

        var settlementIds = paged.Select(s => s.Id).ToList();
        var payoutRows = await _context.B2CPayouts.AsNoTracking()
            .Where(p => p.SettlementId != null && settlementIds.Contains(p.SettlementId.Value) && p.Status != "Rejected" && p.Status != "Failed")
            .OrderByDescending(p => p.RequestedAt)
            .Select(p => new { SettlementId = p.SettlementId!.Value, p.Id, p.Status }).ToListAsync();
        var payoutBySettlement = payoutRows.GroupBy(p => p.SettlementId).ToDictionary(g => g.Key, g => g.First());

        var data = paged.Select(s => new
        {
            s.Id,
            s.TenantId,
            s.VacateRequestId,
            payoutId = payoutBySettlement.TryGetValue(s.Id, out var po) ? (Guid?)po.Id : null,
            payoutStatus = payoutBySettlement.TryGetValue(s.Id, out var po2) ? po2.Status : null,
            tenantName = tenants.GetValueOrDefault(s.TenantId, "-"),
            tenantVacated = tenantVacatedIds.Contains(s.TenantId),
            tenantPhone = tenantContacts.ContainsKey(s.TenantId) ? tenantContacts[s.TenantId].PhoneNumber : null,
            tenantEmail = tenantContacts.ContainsKey(s.TenantId) ? tenantContacts[s.TenantId].Email : null,
            houseNumber = houses.GetValueOrDefault(s.HouseId, "-"),
            flatName = flats.GetValueOrDefault(s.FlatId, "-"),
            s.Amount,
            s.Description,
            status = s.PaidAt != null ? "Paid" : "Pending",
            s.PaidAt,
            s.CreatedAt
        });

        return Ok(new
        {
            success = true,
            data,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)total / pageSize),
            totals = new { totalAmount = paidAmount + pendingAmount, paidAmount, pendingAmount, paidCount, pendingCount }
        });
    }

    // GET /api/vacate/refunds/years
    [HttpGet("refunds/years")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetRefundYears()
    {
        var years = await _context.VacateSettlements
            .Where(s => s.Direction == "ManagementOwes" && !s.IsVoided)
            .Select(s => s.CreatedAt.Year)
            .Distinct()
            .OrderByDescending(y => y)
            .ToListAsync();

        return Ok(new { success = true, data = years });
    }

    // PATCH /api/vacate/refunds/{id}/mark-paid
    [HttpPatch("refunds/{id:guid}/mark-paid")]
    [Authorize(Roles = "SuperAdmin,Admin,Accountant")]
    public async Task<IActionResult> MarkRefundPaid(Guid id)
    {
        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.Id == id && !s.IsVoided);

        if (settlement == null)
            return NotFound(new { success = false, message = "Settlement not found." });

        if (settlement.Direction != "ManagementOwes")
            return BadRequest(new { success = false, message = "This is not a refund record." });

        if (settlement.PaidAt != null)
            return BadRequest(new { success = false, message = "This refund has already been marked as paid." });

        if (await _context.B2CPayouts.AnyAsync(p => p.SettlementId == id && (p.Status == "PendingApproval" || p.Status == "Approved" || p.Status == "Submitting" || p.Status == "Submitted" || p.Status == "TimedOut")))
            return BadRequest(new { success = false, message = "An M-Pesa payout is in progress for this refund. Wait for it to finish, or reject it on the Payouts page, before marking it paid by hand." });

        settlement.PaidAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        // Nothing is left to pay once the refund is out: if the tenant's vacate month has passed and they
        // have no arrears, they move to Vacated now rather than at the next sweep.
        bool tenancyClosed = false;
        try { tenancyClosed = await _vacateClosureService.TryCloseForTenantAsync(settlement.TenantId); }
        catch (Exception ex) { _logger.LogError(ex, "Auto-close after refund paid failed for tenant {TenantId}", settlement.TenantId); }

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == settlement.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var tenant = await _context.Tenants.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == settlement.TenantId);
        if (tenant != null)
        {
            try { await _notificationService.SendToUserAsync(settlement.TenantId.ToString(), $"Management has processed your vacate refund for house {houseNumber}. Please check your portal for details.", "property", "Vacate", settlement.VacateRequestId.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of vacate refund payment"); }

            try { await _emailService.SendVacateRefundPaidTenantEmailAsync(tenant.Email, tenant.FirstName, houseNumber, tenant.Id.ToString(), true); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate refund paid email to tenant"); }
        }

        return Ok(new { success = true, message = "Refund marked as paid.", tenancyClosed });
    }

    // GET /api/vacate/{id}/messages
    [HttpGet("{id:guid}/messages")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetVacateMessages(Guid id)
    {
        var vacateRequest = await _context.VacateRequests.FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var messages = await _context.VacateMessages
            .Where(m => m.VacateRequestId == id)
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

    // POST /api/vacate/{id}/messages
    [HttpPost("{id:guid}/messages")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> SendVacateMessage(Guid id, [FromBody] VacateMessageDto dto)
    {
        var vacateRequest = await _context.VacateRequests.FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.Status == "Cancelled" || vacateRequest.ClosedAt != null)
            return BadRequest(new { success = false, message = "This vacate request is closed. Messaging is disabled." });

        if (string.IsNullOrWhiteSpace(dto.Message))
            return BadRequest(new { success = false, message = "Message cannot be empty." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var message = new VacateMessage
        {
            VacateRequestId = id,
            SenderRole = "Management",
            SenderUserId = GetCallerId(),
            Message = dto.Message,
            IsReadByManagement = true,
            IsReadByTenant = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.VacateMessages.Add(message);
        await _context.SaveChangesAsync();

        try { await _notificationService.SendToUserAsync(vacateRequest.TenantId.ToString(), $"New message on your vacate request for house {houseNumber}: {dto.Message}", "property", "Vacate", vacateRequest.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant of new management vacate message"); }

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

    // GET /api/vacate/tenant/{id}/messages
    [HttpGet("tenant/{id:guid}/messages")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> GetTenantVacateMessages(Guid id)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted && v.TenantId == GetCallerId());
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        // Same rule as GetTenantVacateRequest: a request from an earlier tenancy on this account is not this tenant's now.
        var me = await _context.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == GetCallerId());
        if (me == null || vacateRequest.TenancyCycle != me.TenancyCycle)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var messages = await _context.VacateMessages
            .Where(m => m.VacateRequestId == id)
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

    // POST /api/vacate/tenant/{id}/messages
    [HttpPost("tenant/{id:guid}/messages")]
    [Authorize(Roles = "Tenant")]
    public async Task<IActionResult> SendTenantVacateMessage(Guid id, [FromBody] VacateMessageDto dto)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted && v.TenantId == GetCallerId());
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        // Same rule as GetTenantVacateRequest: a request from an earlier tenancy on this account is not this tenant's now.
        var me = await _context.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == GetCallerId());
        if (me == null || vacateRequest.TenancyCycle != me.TenancyCycle)
            return NotFound(new { success = false, message = "Vacate request not found." });

        if (vacateRequest.Status == "Cancelled" || vacateRequest.ClosedAt != null)
            return BadRequest(new { success = false, message = "This vacate request is closed. Messaging is disabled." });

        if (string.IsNullOrWhiteSpace(dto.Message))
            return BadRequest(new { success = false, message = "Message cannot be empty." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";

        var message = new VacateMessage
        {
            VacateRequestId = id,
            SenderRole = "Tenant",
            SenderUserId = GetCallerId(),
            Message = dto.Message,
            IsReadByManagement = false,
            IsReadByTenant = true,
            CreatedAt = DateTime.UtcNow
        };

        _context.VacateMessages.Add(message);
        await _context.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                $"New message from tenant on vacate request for house {houseNumber}: {dto.Message}",
                "property", "Vacate", vacateRequest.Id.ToString());
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of new tenant vacate message"); }

        // Messages are in-app only (the notification above): no email per message (decided 19 Dec 2026).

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

    // GET /api/vacate/leaving-balances
    // Tenants whose move-out month has passed (SettlingVacate): login is closed and the house is released, so
    // management/agents settle what they still owe on their behalf (see LeavingBalanceService).
    [HttpGet("leaving-balances")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant,Agent")]
    public async Task<IActionResult> GetLeavingBalances([FromQuery] LeavingBalanceFilters filters)
    {
        filters.AgentId = User.IsInRole("Agent") ? GetCallerId() : null;
        var rows = await _leavingBalanceService.GetAsync(filters);
        return Ok(new { success = true, data = rows, totals = LeavingBalanceService.Totals(rows) });
    }

    // GET /api/vacate/{id}/clear-checklist
    [HttpGet("{id:guid}/clear-checklist")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> GetClearChecklist(Guid id)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var tenant = await _context.Tenants.IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId && !t.IsDeleted);
        if (tenant == null)
            return NotFound(new { success = false, message = "Tenant not found." });

        if (tenant.TenantStatus != TenantStatus.SettlingVacate)
            return Ok(new
            {
                success = true,
                eligible = false,
                message = "Tenant is not yet in SettlingVacate status. Clearance is not yet applicable."
            });

        // Vacate arrears = only rows whose due date has passed, up to and including the vacate month.
        // Rows after the vacate month are forfeited at settlement, so their unpaid remainder is never owed.
        // STRICT overdue test — not the looser "payable now" duePayments query in PaymentController/
        // PortalPaymentController, which includes the current month before its due date.
        var todayUtc = ShmsBackend.Api.Utilities.Eat.Today;
        var arrears = await _context.Payments
            .Where(p => p.TenantId == vacateRequest.TenantId
                && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted
                && p.DueDate < todayUtc
                && (p.Year < vacateRequest.VacateYear
                    || (p.Year == vacateRequest.VacateYear && p.Month <= vacateRequest.VacateMonth))
                && (p.PaymentStatus == PaymentTransactionStatus.Overdue
                    || p.PaymentStatus == PaymentTransactionStatus.Pending
                    || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid))
            .SumAsync(p => p.Balance);

        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.VacateRequestId == id && !s.IsVoided);

        var isSettlementClear = settlement == null || settlement.PaidAt != null;

        var canClear = arrears == 0 && isSettlementClear;

        return Ok(new
        {
            success = true,
            eligible = true,
            data = new
            {
                arrearsAmount = arrears,
                arrearsCleared = arrears == 0,
                settlementDirection = settlement?.Direction,
                settlementPaid = settlement == null || settlement.PaidAt != null,
                settlementRequiresPayment = settlement != null && settlement.Direction == "TenantOwes",
                hasRefundPending = settlement != null && settlement.Direction == "ManagementOwes" && settlement.PaidAt == null,
                canClear
            }
        });
    }

    // POST /api/vacate/run-auto-close — runs the same sweep the scheduler runs every 15 minutes:
    // tenancies whose vacate month has passed and who owe nothing are closed out (moved to Vacated).
    [HttpPost("run-auto-close")]
    [Authorize(Roles = "SuperAdmin,Admin")]
    public async Task<IActionResult> RunAutoClose()
    {
        var closed = await _vacateClosureService.RunAutoCloseSweepAsync();
        return Ok(new { success = true, closed });
    }

    // PATCH /api/vacate/{id}/clear
    [HttpPatch("{id:guid}/clear")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> ClearVacateRequest(Guid id)
    {
        var vacateRequest = await _context.VacateRequests
            .FirstOrDefaultAsync(v => v.Id == id && !v.IsDeleted);
        if (vacateRequest == null)
            return NotFound(new { success = false, message = "Vacate request not found." });

        var tenant = await _context.Tenants.IgnoreQueryFilters()
            .Include(t => t.House)
            .FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId && !t.IsDeleted);
        if (tenant == null)
            return NotFound(new { success = false, message = "Tenant not found." });

        // Same rule as GetClearChecklist: due rows only, nothing after the vacate month.
        // STRICT overdue test — not the looser "payable now" duePayments query in PaymentController/
        // PortalPaymentController, which includes the current month before its due date.
        var todayUtc = ShmsBackend.Api.Utilities.Eat.Today;
        var arrears = await _context.Payments
            .Where(p => p.TenantId == vacateRequest.TenantId
                && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted
                && p.DueDate < todayUtc
                && (p.Year < vacateRequest.VacateYear
                    || (p.Year == vacateRequest.VacateYear && p.Month <= vacateRequest.VacateMonth))
                && (p.PaymentStatus == PaymentTransactionStatus.Overdue
                    || p.PaymentStatus == PaymentTransactionStatus.Pending
                    || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid))
            .SumAsync(p => p.Balance);

        if (arrears > 0)
            return BadRequest(new { success = false, message = $"Tenant has KES {arrears:N2} in outstanding arrears. Clear before closing out." });

        var settlement = await _context.VacateSettlements
            .FirstOrDefaultAsync(s => s.VacateRequestId == id && !s.IsVoided);

        if (settlement != null && settlement.PaidAt == null)
            return BadRequest(new { success = false, message = settlement.Direction == "TenantOwes"
                ? "Tenant still owes a settlement payment. This must be paid before clearance."
                : "The refund has not been marked as paid yet. Mark it paid on the Refunds list first." });

        await _vacateClosureService.CloseAsync(vacateRequest, tenant, GetCallerId());

        return Ok(new { success = true, message = "Vacate request closed out successfully." });
    }

    // GET /api/vacate/forfeited-advances/all
    [HttpGet("forfeited-advances/all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetAllForfeitedAdvances(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] Guid? tenantId = null,
        [FromQuery] Guid? houseId = null,
        [FromQuery] Guid? flatId = null,
        [FromQuery] int? month = null,
        [FromQuery] int? year = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] decimal? minAmount = null,
        [FromQuery] decimal? maxAmount = null,
        [FromQuery] string? search = null)
    {
        var query = _context.VacateForfeitedAdvances.Where(f => !f.IsVoided).AsQueryable();
        if (tenantId.HasValue) query = query.Where(f => f.TenantId == tenantId.Value);
        if (houseId.HasValue) query = query.Where(f => f.HouseId == houseId.Value);
        if (flatId.HasValue) query = query.Where(f => f.FlatId == flatId.Value);
        if (month.HasValue) query = query.Where(f => f.CreatedAt.Month == month.Value);
        if (year.HasValue) query = query.Where(f => f.CreatedAt.Year == year.Value);
        if (fromDate.HasValue) query = query.Where(f => f.CreatedAt >= fromDate.Value);
        if (toDate.HasValue) query = query.Where(f => f.CreatedAt < toDate.Value.Date.AddDays(1));
        if (minAmount.HasValue) query = query.Where(f => f.AmountForfeitedUnused >= minAmount.Value);
        if (maxAmount.HasValue) query = query.Where(f => f.AmountForfeitedUnused <= maxAmount.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            // VacateForfeitedAdvance has no Description/Reason field at all (confirmed by reading
            // the entity), so unlike Refunds/Deductions there is nothing free-text to match beyond
            // Tenant/House — Amount is skipped per the same no-numeric-search convention as Deductions.
            query = query.Where(x =>
                _context.Tenants.IgnoreQueryFilters().Any(t => t.Id == x.TenantId &&
                    (t.FirstName.Contains(s) || t.LastName.Contains(s) || t.Email.Contains(s))) ||
                _context.Houses.Any(h => h.Id == x.HouseId && h.HouseNumber.Contains(s)));
        }

        // Totals follow the active filters so the cards always match the rows below.
        var totalForfeited = await query.SumAsync(f => (decimal?)f.AmountForfeitedUnused) ?? 0m;
        var totalAppliedToDamages = await query.SumAsync(f => (decimal?)f.AmountAppliedToDamages) ?? 0m;

        var total = await query.CountAsync();
        var paged = await query.OrderByDescending(f => f.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();

        var tenantIds = paged.Select(f => f.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => $"{t.FirstName} {t.LastName}");

        var houseIds = paged.Select(f => f.HouseId).Distinct().ToList();
        var houses = await _context.Houses
            .Where(h => houseIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HouseNumber);

        var flatIdsF = paged.Select(f => f.FlatId).Distinct().ToList();
        var flatsF = await _context.Flats
            .Where(fl => flatIdsF.Contains(fl.Id))
            .ToDictionaryAsync(fl => fl.Id, fl => fl.FlatName);
        var tenantEmails = await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Email);
        var tenantVacatedIdsF = (await _context.Tenants.IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id) && t.IsDeleted)
            .Select(t => t.Id).ToListAsync()).ToHashSet();

        var data = paged.Select(f => new
        {
            f.Id,
            f.TenantId,
            tenantName = tenants.GetValueOrDefault(f.TenantId, "-"),
            tenantVacated = tenantVacatedIdsF.Contains(f.TenantId),
            tenantEmail = tenantEmails.GetValueOrDefault(f.TenantId),
            houseNumber = houses.GetValueOrDefault(f.HouseId, "-"),
            flatName = flatsF.GetValueOrDefault(f.FlatId, "-"),
            totalAdvance = f.TotalAdvanceAmount,
            appliedToDamages = f.AmountAppliedToDamages,
            forfeitedUnused = f.AmountForfeitedUnused,
            closedAt = f.CreatedAt,
            f.CreatedAt
        });

        return Ok(new
        {
            success = true,
            data,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)total / pageSize),
            totals = new { totalForfeited, appliedToDamages = totalAppliedToDamages }
        });
    }

    // GET /api/vacate/forfeited-advances/years
    [HttpGet("forfeited-advances/years")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetForfeitedAdvanceYears()
    {
        var years = await _context.VacateForfeitedAdvances
            .Where(f => !f.IsVoided)
            .Select(f => f.CreatedAt.Year)
            .Distinct()
            .OrderByDescending(y => y)
            .ToListAsync();

        return Ok(new { success = true, data = years });
    }
}

public class CreateVacateRequestDto
{
    public Guid TenantId { get; set; }
    public int VacateMonth { get; set; }
    public int VacateYear { get; set; }
}

public class CancelVacateRequestDto
{
    public string? Reason { get; set; }
}

public class AddVacateInspectionLineDto
{
    public string Description { get; set; } = string.Empty;
}

public class VacateApprovalActionDto
{
    public bool Approved { get; set; }
    public string? Notes { get; set; }
    public List<VacateLineAmountDto>? LineAmounts { get; set; }
}

public class VacateLineAmountDto
{
    public Guid LineId { get; set; }
    [WholeShillings(AllowZero = true)] public decimal Amount { get; set; }
}

public class VacateResubmitDto
{
    public List<VacateLineAmountDto>? LineAmounts { get; set; }
}

public class VacateFinalRemarksDto
{
    public string Remarks { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
}

public class VacateAppealSubmitDto
{
    public List<VacateAppealLineDto> Lines { get; set; } = new();
}

public class VacateAppealDenyDto
{
    public string? Response { get; set; }
}

public class VacateAppealLineDto
{
    public Guid LineId { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class VacateSettlementPayDto
{
    public string PhoneNumber { get; set; } = string.Empty;
}

public class VacateMessageDto
{
    public string Message { get; set; } = string.Empty;
}
