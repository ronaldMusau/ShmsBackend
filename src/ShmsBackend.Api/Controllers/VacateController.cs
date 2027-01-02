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
    private readonly VacateNoticeService _notice;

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
        LeavingBalanceService leavingBalanceService,
        VacateNoticeService notice)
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
        _notice = notice;
    }

    // ── Moving-out notice stage (rebuild, Ronald, 2 Jan 2027) ───────────────────────────────────────────────
    // A notice is approved first (Status "NoticePending" while its approval steps run), then the inspection,
    // damages and settlement follow as before from Status "Open". Once the notice is approved the moving-out month
    // can be cancelled or moved (later or earlier, through the same approvers) until that month arrives or an
    // incoming tenant has paid. Staff and the agent may do it for the tenant; the tenant is always told.

    private static bool MonthHasArrived(VacateRequest v)
    {
        var now = ShmsBackend.Api.Utilities.Eat.Now;
        return now.Year * 12 + now.Month >= v.VacateYear * 12 + v.VacateMonth;
    }

    // Why the notice can no longer be cancelled or moved, or null when it still can be.
    private async Task<string?> ChangeBlockedReasonAsync(VacateRequest v)
    {
        if (v.Status is "Cancelled" or "Closed" or "NoticeRejected" || v.ClosedAt != null)
            return "This moving-out notice is no longer open.";
        if (v.InspectionSubmittedAt != null || v.Status is "AwaitingApproval" or "AwaitingFinalRemarks" or "Approved" or "Rejected" or "UnderAppeal"
            || await _context.VacateSettlements.AnyAsync(s => s.VacateRequestId == v.Id))
            return "The moving-out inspection has already been done, so the notice can no longer be changed.";
        if (v.NoticeApprovedAt != null && MonthHasArrived(v))
            return $"The moving-out month ({VacateNoticeService.MonthLabel(v.VacateYear, v.VacateMonth)}) has arrived, so the notice can no longer be changed.";
        if (await _notice.PaidSuccessorExistsAsync(v))
            return "A new tenant has already paid to move in after you, so the moving-out month can no longer be changed.";
        return null;
    }

    private async Task<bool> CallerMayActForTenantAsync(VacateRequest v, string callerRole, Guid callerId)
    {
        if (callerRole == "Tenant") return v.TenantId == callerId;
        if (callerRole == "Agent")
            return v.AssignedAgentId == callerId || await _context.AgentFlats.AnyAsync(af => af.FlatId == v.FlatId && af.AgentId == callerId);
        return callerRole is "SuperAdmin" or "Admin" or "Secretary" or "Manager";
    }

    // forLandlord: landlords see no money on a moving-out notice, from the request to the end (Ronald, 2 Jan 2027).
    private async Task<object> NoticeInfoAsync(VacateRequest v, bool forLandlord = false)
    {
        var blocked = await ChangeBlockedReasonAsync(v);
        return new
        {
            tenantId = v.TenantId,
            // The agent inspects in the moving-out month (2 Jan 2027), not before.
            inspectionOpen = v.NoticeApprovedAt != null && MonthHasArrived(v) && v.Status == "Open" && v.InspectionSubmittedAt == null,
            noticeApprovedAt = v.NoticeApprovedAt,
            noticePending = v.Status == "NoticePending",
            depositMonthsCovered = v.SitDeposit ? Math.Max(1, v.DepositMonthsCovered) : 0,
            forfeitAcceptedAmount = forLandlord ? null : v.ForfeitAcceptedAmount,
            proposedVacateMonth = v.ProposedVacateMonth,
            proposedVacateYear = v.ProposedVacateYear,
            proposedLabel = v.ProposedVacateMonth.HasValue && v.ProposedVacateYear.HasValue
                ? VacateNoticeService.MonthLabel(v.ProposedVacateYear.Value, v.ProposedVacateMonth.Value) : null,
            proposedChangeAt = v.ProposedChangeAt,
            proposedChangeReason = forLandlord ? null : v.ProposedChangeReason,
            proposedForfeitAmount = forLandlord ? null : v.ProposedForfeitAcceptedAmount,
            canCancel = blocked == null,
            canChangeMonth = blocked == null && v.NoticeApprovedAt != null && v.ProposedVacateMonth == null,
            changeBlockedReason = blocked
        };
    }

    private async Task NotifyTenantOfNoticeAsync(VacateRequest v, string message)
    {
        try { await _notificationService.SendForcedToUserAsync(v.TenantId.ToString(), message, "property", "Vacate", v.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify tenant {TenantId} about their moving-out notice", v.TenantId); }
    }

    private async Task NotifyFirstApproverAsync(ApprovalSequenceStep step, string what, VacateRequest v, string houseNumber)
    {
        try { await _notificationService.SendToUserAsync(step.ApproverId.ToString(), $"{what} for house {houseNumber} needs your approval (step {step.StepOrder}).", "property", "Vacate", v.Id.ToString()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to notify approver of {What}", what); }
        var approver = await ApproverLookup.GetContactAsync(_context, step.ApproverId);
        if (approver != null)
        {
            try { await _emailService.SendApprovalStepEmailAsync(approver.Email, approver.FirstName, $"{what} — {houseNumber}", step.StepOrder, approver.Id.ToString(), approver.IsPortalUser); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to send approval-step email for {What}", what); }
        }
    }

    private Guid GetCallerId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    // GET /api/vacate/eligibility/{tenantId}
    [HttpGet("eligibility/{tenantId:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Agent,Tenant")]
    public async Task<IActionResult> GetEligibility(Guid tenantId)
    {
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (callerRole == "Tenant" && GetCallerId() != tenantId)
            return Forbid();
        var callerIdForAgent = GetCallerId();
        if (callerRole == "Agent" && !await _context.Tenants.AnyAsync(t => t.Id == tenantId && t.House != null
                && _context.AgentFlats.Any(af => af.FlatId == t.House.FlatId && af.AgentId == callerIdForAgent)))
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

        var nairobiNow = ShmsBackend.Api.Utilities.Eat.Now;
        var deadlineDay = tenant.House.Flat.VacateNoticeDeadlineDay;
        var windowOpen = nairobiNow.Day <= deadlineDay;
        var depositMonths = await _notice.DepositMonthsForAsync(tenant, tenant.House.Flat);
        var allowed = VacateMonthRules.AllowedMonths(nairobiNow, deadlineDay, depositMonths);

        // Anchored at the earliest month the tenant may pick: the most that can be at risk. The breakdown for the
        // month actually picked comes from GET preview, and CreateRequest checks it again.
        var advanceCredit = await _paymentService.GetForfeitableAdvanceAsync(
            tenantId, tenant.House.Id, tenant.TenancyCycle, allowed[0].Month, allowed[0].Year, depositMonths);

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
                allowedMonths = allowed
                    .Select(m => new { month = m.Month, year = m.Year, label = m.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture) }),
                sitDeposit = depositMonths > 0,
                depositMonthsCovered = depositMonths,
                depositFee = tenant.House.DepositFee,
                activeRequestId = activeRequest?.Id
            }
        });
    }

    // GET /api/vacate/preview/{tenantId}?month=&year= — what a moving-out month means for this tenant, shown before
    // the notice (or a change of month) is sent: the deposit's months, rent still to pay and what will be forfeited.
    [HttpGet("preview/{tenantId:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Agent,Tenant")]
    public async Task<IActionResult> GetPreview(Guid tenantId, [FromQuery] int month, [FromQuery] int year)
    {
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (callerRole == "Tenant" && GetCallerId() != tenantId)
            return Forbid();
        var tenant = await _context.Tenants.Include(t => t.House).ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == tenantId && !t.IsDeleted);
        if (tenant?.House?.Flat == null)
            return NotFound(new { success = false, message = "Tenant not found." });
        var previewCaller = GetCallerId();
        if (callerRole == "Agent" && !await _context.AgentFlats.AnyAsync(af => af.FlatId == tenant.House.FlatId && af.AgentId == previewCaller))
            return Forbid();
        if (month < 1 || month > 12 || year < 2000 || year > 2200)
            return BadRequest(new { success = false, message = "Pick a moving-out month." });

        var depositMonths = await _notice.DepositMonthsForAsync(tenant, tenant.House.Flat);
        var breakdown = await _notice.BreakdownAsync(tenant, tenant.House, month, year, depositMonths);
        return Ok(new { success = true, data = breakdown });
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

        if (callerRole == "Agent" && !await _context.AgentFlats.AnyAsync(af => af.FlatId == tenant.House.FlatId && af.AgentId == callerId))
            return Forbid();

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
        var depositMonths = await _notice.DepositMonthsForAsync(tenant, tenant.House.Flat);
        var allowed = VacateMonthRules.AllowedMonths(now, tenant.House.Flat.VacateNoticeDeadlineDay, depositMonths);
        if (!allowed.Contains(requestDate))
            return BadRequest(new
            {
                success = false,
                message = depositMonths > 0
                    ? $"Pick a month from {allowed[0]:MMMM yyyy} to {allowed[^1]:MMMM yyyy}. Your deposit covers your last {depositMonths} month{(depositMonths == 1 ? "" : "s")}."
                    : $"Pick a month from {allowed[0]:MMMM yyyy} to {allowed[^1]:MMMM yyyy}."
            });

        // Money paid ahead is not a block any more (2 Jan 2027): whoever gives the notice sees what will be forfeited
        // and confirms it. Nothing is taken until the moving-out month, after the arrears and damages are settled.
        var breakdown = await _notice.BreakdownAsync(tenant, tenant.House, dto.VacateMonth, dto.VacateYear, depositMonths);
        if (breakdown.ForfeitAmount > 0 && !dto.AcceptForfeit)
            return BadRequest(new
            {
                success = false,
                errorType = "ForfeitConfirmNeeded",
                breakdown,
                message = $"KES {breakdown.ForfeitAmount:N0} paid ahead will be forfeited if you move out in {breakdown.VacateLabel}. Confirm to go on."
            });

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

        var firstStep = await _context.ApprovalSequenceSteps
            .Where(s => s.Module == "Vacate")
            .OrderBy(s => s.StepOrder)
            .FirstOrDefaultAsync();
        if (firstStep == null)
            return BadRequest(new { success = false, message = "No approval sequence has been configured for Vacate. Please contact management." });

        var vacateRequest = new VacateRequest
        {
            Id = Guid.NewGuid(),
            TenantId = dto.TenantId,
            TenancyCycle = tenant.TenancyCycle,
            HouseId = tenant.House.Id,
            FlatId = tenant.House.Flat.Id,
            LandlordId = tenant.House.Flat.LandlordId,
            // The notice is approved first; the inspection starts only after that.
            Status = "NoticePending",
            CurrentApprovalStepOrder = firstStep.StepOrder,
            VacateMonth = dto.VacateMonth,
            VacateYear = dto.VacateYear,
            SitDeposit = depositMonths > 0,
            DepositMonthsCovered = depositMonths,
            ForfeitAcceptedAmount = breakdown.ForfeitAmount > 0 ? breakdown.ForfeitAmount : null,
            ForfeitAcceptedAt = breakdown.ForfeitAmount > 0 ? DateTime.UtcNow : null,
            AssignedAgentId = agentAssignment.AgentId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.VacateRequests.Add(vacateRequest);
        await _context.SaveChangesAsync();

        var houseNumber = tenant.House.HouseNumber;
        await NotifyFirstApproverAsync(firstStep, "A moving-out notice", vacateRequest, houseNumber);
        if (callerRole != "Tenant")
            await NotifyTenantOfNoticeAsync(vacateRequest,
                $"A moving-out notice for {breakdown.VacateLabel} has been given for your house {houseNumber} and is waiting for approval.");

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

        if (!await CallerMayActForTenantAsync(vacateRequest, callerRole, callerId))
            return Forbid();

        // 2 Jan 2027: a notice can be cancelled, with nothing lost, until the moving-out month arrives, the
        // inspection is done, or an incoming tenant has paid. After that the tenant leaves in that month.
        var blocked = await ChangeBlockedReasonAsync(vacateRequest);
        if (blocked != null)
            return BadRequest(new { success = false, message = blocked });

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

        // Nothing is lost: rent rows the deposit was covering owe their rent again, and an incoming tenant who
        // registered but hasn't paid is taken off the house.
        await _notice.RestoreDepositMonthsAsync(vacateRequest);
        await _notice.RemoveUnpaidSuccessorsAsync(vacateRequest);
        vacateRequest.ProposedVacateMonth = null;
        vacateRequest.ProposedVacateYear = null;
        vacateRequest.ChangeApprovalStepOrder = null;
        vacateRequest.CurrentApprovalStepOrder = null;
        vacateRequest.Status = "Cancelled";
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        if (callerRole != "Tenant")
            await NotifyTenantOfNoticeAsync(vacateRequest,
                $"Your moving-out notice for {VacateNoticeService.MonthLabel(vacateRequest.VacateYear, vacateRequest.VacateMonth)} (house {houseNumber}) has been cancelled. You stay in the house as before.");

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
            v.NoticeApprovedAt,
            v.ProposedVacateMonth,
            v.ProposedVacateYear,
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

        var noticeInfo = await NoticeInfoAsync(vacateRequest);
        return Ok(new
        {
            success = true,
            data = new
            {
                notice = noticeInfo,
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

        // The inspection is done in the moving-out month (2 Jan 2027): doing it earlier would stop the tenant from
        // cancelling or changing the month, which they may do until then.
        if (vacateRequest.NoticeApprovedAt == null || !MonthHasArrived(vacateRequest))
            return BadRequest(new { success = false, message = $"The inspection opens in {VacateNoticeService.MonthLabel(vacateRequest.VacateYear, vacateRequest.VacateMonth)}, the moving-out month." });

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

        if (vacateRequest.NoticeApprovedAt == null || !MonthHasArrived(vacateRequest))
            return BadRequest(new { success = false, message = $"The inspection opens in {VacateNoticeService.MonthLabel(vacateRequest.VacateYear, vacateRequest.VacateMonth)}, the moving-out month." });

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
            v.NoticeApprovedAt,
            v.ProposedVacateMonth,
            v.ProposedVacateYear,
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

        // Three kinds of decision share the Vacate approvers (2 Jan 2027): a new notice, a change of month, and the
        // damages after the inspection.
        var requests = await _context.VacateRequests
            .Where(v => !v.IsDeleted
                && ((v.CurrentApprovalStepOrder != null && myStepOrders.Contains(v.CurrentApprovalStepOrder.Value))
                    || (v.ChangeApprovalStepOrder != null && myStepOrders.Contains(v.ChangeApprovalStepOrder.Value))))
            .OrderBy(v => v.InspectionSubmittedAt ?? v.ProposedChangeAt ?? v.CreatedAt)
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
            v.InspectionSubmittedAt,
            // "MonthChange" when this approver's step is on a change of month, "Notice" for a new notice, else "Inspection".
            Stage = v.ChangeApprovalStepOrder != null && myStepOrders.Contains(v.ChangeApprovalStepOrder.Value) ? "MonthChange"
                : v.Status == "NoticePending" ? "Notice" : "Inspection",
            StepOrder = v.ChangeApprovalStepOrder != null && myStepOrders.Contains(v.ChangeApprovalStepOrder.Value)
                ? v.ChangeApprovalStepOrder : v.CurrentApprovalStepOrder,
            v.ProposedVacateMonth,
            v.ProposedVacateYear,
            v.ProposedChangeReason,
            v.CreatedAt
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
                stage = a.Stage,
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

        var noticeInfo = await NoticeInfoAsync(vacateRequest);
        return Ok(new
        {
            success = true,
            data = new
            {
                notice = noticeInfo,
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
                    a.Stage,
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

        var noticeInfo = await NoticeInfoAsync(vacateRequest);
        return Ok(new
        {
            success = true,
            data = new
            {
                notice = noticeInfo,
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
            // Final remarks are left out for landlords: staff write the settlement figures there (2 Jan 2027).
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

        var noticeInfo = await NoticeInfoAsync(vacateRequest, forLandlord: true);
        return Ok(new
        {
            success = true,
            data = new
            {
                notice = noticeInfo,
                id = vacateRequest.Id,
                status = vacateRequest.Status,
                vacateMonth = vacateRequest.VacateMonth,
                vacateYear = vacateRequest.VacateYear,
                createdAt = vacateRequest.CreatedAt,
                inspectionAssignedAt = vacateRequest.InspectionAssignedAt,
                inspectionSubmittedAt = vacateRequest.InspectionSubmittedAt,
                settledAt = vacateRequest.SettledAt,
                // No final remarks for landlords: staff write the settlement figures there (2 Jan 2027).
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

        if (vacateRequest.Status == "NoticePending")
            return await ActOnNoticeAsync(vacateRequest, steps, currentStep, dto, callerId);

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

    // The notice-stage decision (2 Jan 2027). No money figures here: the approvers decide on the notice itself.
    private async Task<IActionResult> ActOnNoticeAsync(VacateRequest vacateRequest, List<ApprovalSequenceStep> steps,
        ApprovalSequenceStep currentStep, VacateApprovalActionDto dto, Guid callerId)
    {
        if (!dto.Approved && string.IsNullOrWhiteSpace(dto.Notes))
            return BadRequest(new { success = false, message = "Rejection notes are required." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        var houseNumber = house?.HouseNumber ?? "";
        var monthLabel = VacateNoticeService.MonthLabel(vacateRequest.VacateYear, vacateRequest.VacateMonth);

        _context.VacateApprovalActions.Add(new VacateApprovalAction
        {
            Id = Guid.NewGuid(),
            VacateRequestId = vacateRequest.Id,
            AttemptNumber = vacateRequest.ApprovalAttemptNumber,
            StepOrder = currentStep.StepOrder,
            Stage = "Notice",
            ApproverId = callerId,
            Decision = dto.Approved ? "Approved" : "Rejected",
            Notes = dto.Notes,
            ActionedAt = DateTime.UtcNow
        });

        if (!dto.Approved)
        {
            // A refused notice is finished; the tenant may give a new one.
            vacateRequest.CurrentApprovalStepOrder = null;
            vacateRequest.Status = "NoticeRejected";
            vacateRequest.ClosedAt = DateTime.UtcNow;
            vacateRequest.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await NotifyTenantOfNoticeAsync(vacateRequest,
                $"Your moving-out notice for {monthLabel} (house {houseNumber}) was not approved. Reason: {dto.Notes}");
            return Ok(new { success = true, message = "The notice was refused. The tenant has been told." });
        }

        var nextStep = steps.FirstOrDefault(s => s.StepOrder > currentStep.StepOrder);
        if (nextStep != null)
        {
            vacateRequest.CurrentApprovalStepOrder = nextStep.StepOrder;
            vacateRequest.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await NotifyFirstApproverAsync(nextStep, "A moving-out notice", vacateRequest, houseNumber);
            return Ok(new { success = true, message = "Approved. Advanced to the next approval step." });
        }

        // Money may have changed since the notice was given (a payment came in): the arrears rule still holds.
        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        var today = ShmsBackend.Api.Utilities.Eat.Today;
        var arrears = await _context.Payments
            .Where(p => p.TenantId == vacateRequest.TenantId && p.TenancyCycle == vacateRequest.TenancyCycle && !p.IsDeleted
                && p.DueDate < today
                && (p.PaymentStatus == PaymentTransactionStatus.Overdue || p.PaymentStatus == PaymentTransactionStatus.Pending
                    || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid))
            .SumAsync(p => p.Balance);
        if (arrears > 0)
            return BadRequest(new { success = false, message = $"The tenant now owes KES {arrears:N0} in arrears. It must be cleared before the notice can be approved." });

        vacateRequest.CurrentApprovalStepOrder = null;
        vacateRequest.Status = "Open";
        vacateRequest.NoticeApprovedAt = DateTime.UtcNow;
        vacateRequest.InspectionAssignedAt = DateTime.UtcNow;
        vacateRequest.UpdatedAt = DateTime.UtcNow;
        await _notice.ApplyDepositMonthsAsync(vacateRequest);
        await _context.SaveChangesAsync();

        await NotifyTenantOfNoticeAsync(vacateRequest,
            $"Your moving-out notice for {monthLabel} (house {houseNumber}) has been approved. You can still cancel it or change the month until {monthLabel} arrives.");

        if (vacateRequest.AssignedAgentId.HasValue)
        {
            var agent = await _context.Agents.FindAsync(vacateRequest.AssignedAgentId.Value);
            if (agent != null)
            {
                try { await _emailService.SendVacateAssignedAgentEmailAsync(agent.Email, agent.FirstName, houseNumber, agent.Id.ToString(), true); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate inspection email to agent {AgentId}", agent.Id); }
                try { await _notificationService.SendToUserAsync(agent.Id.ToString(), $"The tenant of house {houseNumber} is moving out in {monthLabel}. You will do the moving-out inspection.", "property", "Vacate", vacateRequest.Id.ToString()); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of approved notice"); }
            }
        }
        return Ok(new { success = true, message = "Notice approved. The house can now be listed and the tenant has been told." });
    }

    // POST /api/vacate/{id}/change-month — move an approved notice's month later or earlier (2 Jan 2027). The new
    // month waits for the same approvers; until then the current month stays in force.
    [HttpPost("{id:guid}/change-month")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Agent,Tenant")]
    public async Task<IActionResult> ChangeMonth(Guid id, [FromBody] ChangeVacateMonthDto dto)
    {
        var callerId = GetCallerId();
        var callerRole = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        var v = await _context.VacateRequests.FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted);
        if (v == null)
            return NotFound(new { success = false, message = "Moving-out notice not found." });
        if (!await CallerMayActForTenantAsync(v, callerRole, callerId))
            return Forbid();
        if (v.NoticeApprovedAt == null)
            return BadRequest(new { success = false, message = "The notice is still waiting for approval. Cancel it and give a new one instead." });
        if (v.ProposedVacateMonth != null)
            return BadRequest(new { success = false, message = "A change of month is already waiting for approval." });
        var blocked = await ChangeBlockedReasonAsync(v);
        if (blocked != null)
            return BadRequest(new { success = false, message = blocked });

        var tenant = await _context.Tenants.Include(t => t.House).ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == v.TenantId);
        if (tenant?.House?.Flat == null)
            return BadRequest(new { success = false, message = "Tenant is not assigned to a house." });

        DateTime picked;
        try { picked = new DateTime(dto.VacateYear, dto.VacateMonth, 1); }
        catch { return BadRequest(new { success = false, message = "Invalid moving-out month." }); }
        if (picked.Year == v.VacateYear && picked.Month == v.VacateMonth)
            return BadRequest(new { success = false, message = "That is already the moving-out month." });

        var depositMonths = v.SitDeposit ? Math.Max(1, v.DepositMonthsCovered) : 0;
        var allowed = VacateMonthRules.AllowedMonths(ShmsBackend.Api.Utilities.Eat.Now, tenant.House.Flat.VacateNoticeDeadlineDay, depositMonths);
        if (!allowed.Contains(picked))
            return BadRequest(new { success = false, message = $"Pick a month from {allowed[0]:MMMM yyyy} to {allowed[^1]:MMMM yyyy}." });

        var breakdown = await _notice.BreakdownAsync(tenant, tenant.House, dto.VacateMonth, dto.VacateYear, depositMonths);
        if (breakdown.ForfeitAmount > 0 && !dto.AcceptForfeit)
            return BadRequest(new
            {
                success = false,
                errorType = "ForfeitConfirmNeeded",
                breakdown,
                message = $"KES {breakdown.ForfeitAmount:N0} paid ahead will be forfeited if you move out in {breakdown.VacateLabel}. Confirm to go on."
            });

        var firstStep = await _context.ApprovalSequenceSteps.Where(s => s.Module == "Vacate").OrderBy(s => s.StepOrder).FirstOrDefaultAsync();
        if (firstStep == null)
            return BadRequest(new { success = false, message = "No approval sequence has been configured for Vacate. Please contact management." });

        v.ProposedVacateMonth = dto.VacateMonth;
        v.ProposedVacateYear = dto.VacateYear;
        v.ProposedChangeAt = DateTime.UtcNow;
        v.ProposedChangeById = callerId;
        v.ProposedChangeByRole = callerRole;
        v.ProposedChangeReason = string.IsNullOrWhiteSpace(dto.Reason) ? null : dto.Reason.Trim();
        v.ProposedForfeitAcceptedAmount = breakdown.ForfeitAmount > 0 ? breakdown.ForfeitAmount : null;
        v.ChangeApprovalStepOrder = firstStep.StepOrder;
        v.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        var houseNumber = tenant.House.HouseNumber;
        var from = VacateNoticeService.MonthLabel(v.VacateYear, v.VacateMonth);
        await NotifyFirstApproverAsync(firstStep, $"A change of moving-out month ({from} → {breakdown.VacateLabel})", v, houseNumber);
        if (callerRole != "Tenant")
            await NotifyTenantOfNoticeAsync(v, $"A change of your moving-out month from {from} to {breakdown.VacateLabel} (house {houseNumber}) has been asked for and is waiting for approval. Until then you move out in {from}.");
        return Ok(new { success = true, message = "Sent for approval. The current month stays until it is approved." });
    }

    // PATCH /api/vacate/{id}/month-change-action — an approver's decision on a change of month.
    [HttpPatch("{id:guid}/month-change-action")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager")]
    public async Task<IActionResult> MonthChangeAction(Guid id, [FromBody] VacateMonthChangeActionDto dto)
    {
        var callerId = GetCallerId();
        var v = await _context.VacateRequests.FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted);
        if (v == null)
            return NotFound(new { success = false, message = "Moving-out notice not found." });
        if (v.ProposedVacateMonth == null || v.ProposedVacateYear == null || v.ChangeApprovalStepOrder == null)
            return BadRequest(new { success = false, message = "No change of month is waiting for approval." });

        var steps = await _context.ApprovalSequenceSteps.Where(s => s.Module == "Vacate").OrderBy(s => s.StepOrder).ToListAsync();
        var currentStep = steps.FirstOrDefault(s => s.StepOrder == v.ChangeApprovalStepOrder);
        if (currentStep == null)
            return BadRequest(new { success = false, message = "This change is not waiting for an approval step." });
        if (currentStep.ApproverId != callerId)
            return Forbid();
        if (!dto.Approved && string.IsNullOrWhiteSpace(dto.Notes))
            return BadRequest(new { success = false, message = "Rejection notes are required." });

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == v.HouseId);
        var houseNumber = house?.HouseNumber ?? "";
        var from = VacateNoticeService.MonthLabel(v.VacateYear, v.VacateMonth);
        var to = VacateNoticeService.MonthLabel(v.ProposedVacateYear.Value, v.ProposedVacateMonth.Value);

        _context.VacateApprovalActions.Add(new VacateApprovalAction
        {
            Id = Guid.NewGuid(),
            VacateRequestId = v.Id,
            AttemptNumber = v.ApprovalAttemptNumber,
            StepOrder = currentStep.StepOrder,
            Stage = "MonthChange",
            ApproverId = callerId,
            Decision = dto.Approved ? "Approved" : "Rejected",
            Notes = string.IsNullOrWhiteSpace(dto.Notes) ? $"{from} → {to}" : $"{from} → {to}. {dto.Notes}",
            ActionedAt = DateTime.UtcNow
        });

        void ClearProposal()
        {
            v.ProposedVacateMonth = null;
            v.ProposedVacateYear = null;
            v.ProposedChangeAt = null;
            v.ProposedChangeById = null;
            v.ProposedChangeByRole = null;
            v.ProposedChangeReason = null;
            v.ProposedForfeitAcceptedAmount = null;
            v.ChangeApprovalStepOrder = null;
            v.UpdatedAt = DateTime.UtcNow;
        }

        if (!dto.Approved)
        {
            ClearProposal();
            await _context.SaveChangesAsync();
            await NotifyTenantOfNoticeAsync(v, $"The change of your moving-out month to {to} (house {houseNumber}) was not approved. You still move out in {from}. Reason: {dto.Notes}");
            return Ok(new { success = true, message = "The change was refused. The tenant has been told." });
        }

        var nextStep = steps.FirstOrDefault(s => s.StepOrder > currentStep.StepOrder);
        if (nextStep != null)
        {
            v.ChangeApprovalStepOrder = nextStep.StepOrder;
            v.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await NotifyFirstApproverAsync(nextStep, $"A change of moving-out month ({from} → {to})", v, houseNumber);
            return Ok(new { success = true, message = "Approved. Advanced to the next approval step." });
        }

        // Checked again at the last step: the month may have arrived, or an incoming tenant paid, in the meantime.
        var blocked = await ChangeBlockedReasonAsync(v);
        if (blocked != null)
        {
            ClearProposal();
            await _context.SaveChangesAsync();
            await NotifyTenantOfNoticeAsync(v, $"The change of your moving-out month to {to} (house {houseNumber}) could not be made: {blocked} You move out in {from}.");
            return BadRequest(new { success = false, message = blocked + " The change has been dropped." });
        }

        v.VacateMonth = v.ProposedVacateMonth.Value;
        v.VacateYear = v.ProposedVacateYear.Value;
        v.ForfeitAcceptedAmount = v.ProposedForfeitAcceptedAmount;
        v.ForfeitAcceptedAt = v.ProposedForfeitAcceptedAmount.HasValue ? DateTime.UtcNow : null;
        ClearProposal();
        await _notice.ApplyDepositMonthsAsync(v);
        // An incoming tenant who hasn't paid was given a start month after the old month; they register again.
        var removed = await _notice.RemoveUnpaidSuccessorsAsync(v);
        await _context.SaveChangesAsync();

        await NotifyTenantOfNoticeAsync(v, $"Your moving-out month (house {houseNumber}) has changed from {from} to {to}.");
        if (v.AssignedAgentId.HasValue)
        {
            try { await _notificationService.SendToUserAsync(v.AssignedAgentId.Value.ToString(), $"The tenant of house {houseNumber} now moves out in {to} (was {from}).", "property", "Vacate", v.Id.ToString()); }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify agent of month change"); }
        }
        if (removed > 0)
            _logger.LogInformation("Removed {Count} unpaid incoming registration(s) on house {HouseId} after a month change", removed, v.HouseId);
        return Ok(new { success = true, message = $"Approved. The moving-out month is now {to}." });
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
    // GET /api/vacate/upcoming-moveouts — Upcoming Move-outs (step 3, 2 Jan 2027): every approved moving-out notice
    // whose tenant is still in the house, plus any whose month has passed with no inspection submitted.
    // Staff see all; an agent sees their own flats. Landlords don't use this list.
    [HttpGet("upcoming-moveouts")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant,Agent")]
    public async Task<IActionResult> GetUpcomingMoveOuts()
    {
        var isAgent = User.IsInRole("Agent");
        var callerId = GetCallerId();
        var agentFlatIds = isAgent
            ? await _context.AgentFlats.Where(af => af.AgentId == callerId).Select(af => af.FlatId).ToListAsync()
            : new List<Guid>();

        var notices = await _context.VacateRequests
            .Where(v => !v.IsDeleted && v.NoticeApprovedAt != null && v.ClosedAt == null
                && v.Status != "Cancelled" && v.Status != "Closed" && v.Status != "NoticeRejected"
                && (!isAgent || v.AssignedAgentId == callerId || agentFlatIds.Contains(v.FlatId)))
            .ToListAsync();

        var now = ShmsBackend.Api.Utilities.Eat.Now;
        var nowIndex = now.Year * 12 + now.Month;
        var tenantIds = notices.Select(v => v.TenantId).Distinct().ToList();
        var tenants = await _context.Tenants.Where(t => tenantIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => new { Name = $"{t.FirstName} {t.LastName}", t.TenantStatus });
        var houseIds = notices.Select(v => v.HouseId).Distinct().ToList();
        var houses = await _context.Houses.Where(h => houseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HouseNumber);
        var flatIds = notices.Select(v => v.FlatId).Distinct().ToList();
        var flats = await _context.Flats.Where(f => flatIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.FlatName);
        var agentIds = notices.Where(v => v.AssignedAgentId.HasValue).Select(v => v.AssignedAgentId!.Value).Distinct().ToList();
        var agents = await _context.Agents.Where(a => agentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => $"{a.FirstName} {a.LastName}");

        var rows = new List<object>();
        foreach (var v in notices.OrderBy(v => v.VacateYear).ThenBy(v => v.VacateMonth))
        {
            var monthIndex = v.VacateYear * 12 + v.VacateMonth;
            var stillHere = tenants.TryGetValue(v.TenantId, out var t) && t.TenantStatus != TenantStatus.SettlingVacate;
            // The inspection is done once submitted, or once the notice has moved past Open (older notices may
            // have gone through inspection and approval without the submitted date).
            var inspectionDone = v.InspectionSubmittedAt != null || v.Status is not ("Open" or "NoticePending");
            var inspectionOverdue = monthIndex < nowIndex && !inspectionDone;
            if (!stillHere && !inspectionOverdue) continue;   // gone, with money still open: Move-out Balances

            var owed = stillHere
                ? (await _vacateOwedCalculator.GetOwedThroughMonthAsync(v.TenantId, v.HouseId, v.TenancyCycle, v.VacateMonth, v.VacateYear)).Total
                : 0m;
            var inspection = inspectionDone ? "Submitted"
                : monthIndex > nowIndex ? "NotYet"
                : monthIndex == nowIndex ? "Open" : "Overdue";
            rows.Add(new
            {
                id = v.Id,
                tenantName = t?.Name ?? "-",
                houseNumber = houses.GetValueOrDefault(v.HouseId, "-"),
                flatName = flats.GetValueOrDefault(v.FlatId, "-"),
                vacateMonth = v.VacateMonth,
                vacateYear = v.VacateYear,
                monthLabel = VacateNoticeService.MonthLabel(v.VacateYear, v.VacateMonth),
                when = monthIndex < nowIndex ? "Past" : monthIndex == nowIndex ? "ThisMonth" : monthIndex == nowIndex + 1 ? "NextMonth" : "Later",
                agentName = v.AssignedAgentId.HasValue ? agents.GetValueOrDefault(v.AssignedAgentId.Value) : null,
                sitDeposit = v.SitDeposit,
                depositMonthsCovered = v.SitDeposit ? Math.Max(1, v.DepositMonthsCovered) : 0,
                stillToPay = owed,
                inspection,
                status = v.Status,
                forced = v.InitiationType == "Delinquency",
                incomingPaid = await _notice.PaidSuccessorExistsAsync(v),
                changePending = v.ProposedVacateMonth != null
            });
        }
        return Ok(new { success = true, data = rows });
    }

    // POST /api/vacate/run-move-out-reminders — sends the moving-out month reminders due today now (they also run
    // daily at 08:00 Nairobi). asOf (yyyy-MM-dd) pretends it is that day, on the development machine only, for tests.
    [HttpPost("run-move-out-reminders")]
    [Authorize(Roles = "SuperAdmin,Admin")]
    public async Task<IActionResult> RunMoveOutReminders([FromQuery] DateTime? asOf)
    {
        var env = HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>();
        if (asOf != null && !env.IsDevelopment())
            return BadRequest(new { success = false, message = "asOf can only be used on the development machine." });
        var job = HttpContext.RequestServices.GetRequiredService<MoveOutReminderSchedulerService>();
        var (start, end) = await job.RunAsync(asOf);
        return Ok(new { success = true, start, end });
    }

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
    // The person giving the notice has seen the forfeit breakdown and accepts it (needed only when money is at risk).
    public bool AcceptForfeit { get; set; }
}

public class ChangeVacateMonthDto
{
    public int VacateMonth { get; set; }
    public int VacateYear { get; set; }
    public bool AcceptForfeit { get; set; }
    public string? Reason { get; set; }
}

public class VacateMonthChangeActionDto
{
    public bool Approved { get; set; }
    public string? Notes { get; set; }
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
