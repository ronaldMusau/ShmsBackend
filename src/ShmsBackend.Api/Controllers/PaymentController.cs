using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Api.Helpers;

namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentController : ControllerBase
{
    /// <summary>The signed-in staff member, recorded on a pay-on-behalf prompt so they are told how it ended.</summary>
    private Guid? StaffUserId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var g) ? g : null;

    private readonly IPaymentService _paymentService;
    private readonly IMpesaService _mpesaService;
    private readonly ShmsDbContext _context;
    private readonly ILogger<PaymentController> _logger;
    private readonly ServiceChargeQueryService _serviceChargeQueryService;
    private readonly VacateClosureService _vacateClosureService;

    public PaymentController(
        IPaymentService paymentService,
        IMpesaService mpesaService,
        ShmsDbContext context,
        ILogger<PaymentController> logger,
        ServiceChargeQueryService serviceChargeQueryService,
        VacateClosureService vacateClosureService)
    {
        _vacateClosureService = vacateClosureService;
        _serviceChargeQueryService = serviceChargeQueryService;
        _paymentService = paymentService;
        _mpesaService = mpesaService;
        _context = context;
        _logger = logger;
    }

    private static bool IsAfterMonth(int year, int month, int anchorYear, int anchorMonth)
        => year > anchorYear || (year == anchorYear && month > anchorMonth);

    private BadRequestObjectResult VacateCapExceeded(VacateOwedBreakdown owed)
        => BadRequest(new
        {
            success = false,
            errorType = "VacateCapExceeded",
            message = $"This tenant can pay up to KES {owed.Total:N2} before their vacate month — this would exceed that.",
            vacateOwed = owed
        });

    // POST /api/payments/initiate — create payment record and trigger STK push
    [HttpPost("initiate")]
    [ShmsBackend.Api.Helpers.Idempotent]
    [EnableRateLimiting("payment")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Agent")]
    public async Task<IActionResult> InitiatePayment([FromBody] InitiatePaymentDto dto)
    {
        try
        {
            using var tenantLock = await ShmsBackend.Api.Helpers.TenantPaymentLock.AcquireAsync(dto.TenantId);
            if (User.IsInRole("Agent"))
            {
                var agentIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (!Guid.TryParse(agentIdStr, out var agentId))
                    return Unauthorized();

                var house = await _context.Houses.FindAsync(dto.HouseId);
                if (house == null)
                    return BadRequest(new { success = false, message = "House not found." });

                var authorized = await _context.AgentFlats
                    .AnyAsync(af => af.AgentId == agentId && af.FlatId == house.FlatId);
                if (!authorized)
                    return StatusCode(403, new { success = false, message = "You are not authorized to initiate payments for this flat." });
            }

            var (openSince, liveSince, askedSince) = ShmsBackend.Api.Services.Payment.AttemptStatuses.BlocksNewPromptSql(DateTime.UtcNow);
            var existingProcessing = await _context.PaymentCheckoutAttempts
                .Where(a => a.ProcessedAt == null && a.CreatedAt > openSince && a.Payment!.TenantId == dto.TenantId && !a.Payment.IsDeleted
                         && (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.PaidAtMpesa
                             || (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed && a.ResultDesc == ShmsBackend.Api.Services.Payment.CallbackLogMarks.Held)
                             || ((a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing || a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed) && (a.CreatedAt > liveSince || (a.CreatedAt > askedSince && (a.ResultDesc == null || a.ResultDesc != ShmsBackend.Api.Services.Payment.CallbackLogMarks.NoAnswer))))))
                .FirstOrDefaultAsync();
            if (existingProcessing != null)
                return BadRequest(new { success = false, stillConfirming = true, message = "A payment for this tenant is still being confirmed with M-Pesa. Do not send another prompt. Check Reconciliation if it stays unresolved." });

            // Once a vacate is approved, at most what's still owed through the vacate month can be paid.
            var activeVacate = await _paymentService.GetActiveApprovedVacateRequestAsync(dto.TenantId);
            VacateOwedBreakdown? vacateOwed = activeVacate == null
                ? null
                : await _paymentService.GetOwedThroughMonthAsync(
                    dto.TenantId, activeVacate.HouseId, activeVacate.TenancyCycle, activeVacate.VacateMonth, activeVacate.VacateYear);

            // A leaving (SettlingVacate) tenant can only be charged what is actually overdue — the same figure
            // the Leaving Tenants pages show — never a future month's estimate.
            if (vacateOwed != null
                && await _context.Tenants.AnyAsync(t => t.Id == dto.TenantId && t.TenantStatus == ShmsBackend.Data.Models.Enums.TenantStatus.SettlingVacate))
                vacateOwed.Total = vacateOwed.Overdue;

            Payment payment;
            decimal? arrearsLumpSum = null;
            if (dto.Amount.HasValue)
            {
                var tenant = await _context.Tenants
                    .FirstOrDefaultAsync(t => t.Id == dto.TenantId);
                if (tenant == null)
                    return BadRequest(new { success = false, message = "Tenant not found." });

                // Checked before the advance/initial fallbacks below, which create a row.
                if (vacateOwed != null && dto.Amount.Value > vacateOwed.Total)
                    return VacateCapExceeded(vacateOwed);

                // With an approved vacate, never anchor on a row after the vacate month.
                var targetPayment = await _context.Payments
                    .Where(p => p.TenantId == dto.TenantId && p.HouseId == dto.HouseId
                             && p.TenancyCycle == tenant.TenancyCycle
                             && p.Balance > 0 && !p.IsInitialPayment && !p.IsDeleted
                             && (activeVacate == null
                                 || p.Year < activeVacate.VacateYear
                                 || (p.Year == activeVacate.VacateYear && p.Month <= activeVacate.VacateMonth)))
                    .OrderBy(p => p.Year).ThenBy(p => p.Month)
                    .FirstOrDefaultAsync();

                // Nothing currently owing: an already-onboarded tenant is paying ahead, so target the
                // advance-payment row — CreateInitialPaymentAsync is only for a genuine first payment and
                // would otherwise re-run onboarding (status reset, history row, account-ready email).
                if (targetPayment != null)
                    payment = targetPayment;
                else if (tenant.HasCompletedInitialPayment)
                {
                    var (advanceRow, pastVacateMonth) = await _paymentService.CreateAdvancePaymentRowAsync(dto.TenantId);
                    if (pastVacateMonth && vacateOwed != null)
                        return VacateCapExceeded(vacateOwed);
                    payment = advanceRow ?? throw new Exception("Tenant has no house assigned.");
                }
                else
                    payment = await _paymentService.CreateInitialPaymentAsync(dto.TenantId, dto.HouseId, dto.PhoneNumber);
            }
            else
            {
                var tenant = await _context.Tenants
                    .FirstOrDefaultAsync(t => t.Id == dto.TenantId);
                if (tenant == null)
                    return BadRequest(new { success = false, message = "Tenant not found." });

                if (!tenant.HasCompletedInitialPayment)
                {
                    payment = await _paymentService.CreateInitialPaymentAsync(
                        dto.TenantId, dto.HouseId, dto.PhoneNumber);
                }
                else
                {
                    // No amount means "pay what's currently due" — for an already-onboarded tenant that's
                    // every row still owing. Never prepay or re-run onboarding from this branch.
                    // Bounded at the current month, or the vacate month if that's earlier (same as tenant
                    // self-pay) — a future month's remaining balance isn't owed yet, and a month after the
                    // vacate month never is, so neither is swept into the lump sum.
                    var now = ShmsBackend.Api.Utilities.Eat.Now;   // this month = the Nairobi month
                    var (boundYear, boundMonth) = (now.Year, now.Month);
                    if (activeVacate != null && IsAfterMonth(boundYear, boundMonth, activeVacate.VacateYear, activeVacate.VacateMonth))
                        (boundYear, boundMonth) = (activeVacate.VacateYear, activeVacate.VacateMonth);

                    // "PAYABLE NOW" (calendar month <= bound, no DueDate check) — deliberately looser than the STRICT
                    // overdue test in OverdueController/VacateController (DueDate has passed); used only here, for no-amount pay.
                    var duePayments = await _context.Payments
                        .Where(p => p.TenantId == dto.TenantId && p.HouseId == dto.HouseId
                                 && p.TenancyCycle == tenant.TenancyCycle
                                 && p.Balance > 0 && !p.IsInitialPayment && !p.IsDeleted
                                 && (p.Year < boundYear || (p.Year == boundYear && p.Month <= boundMonth)))
                        .OrderBy(p => p.Year).ThenBy(p => p.Month)
                        .ToListAsync();

                    if (duePayments.Count == 0)
                        return BadRequest(new { success = false, message = "This tenant has no outstanding balance. Enter an amount to pay in advance." });

                    // Oldest row anchors the STK push. With several rows owing, charge the combined balance
                    // as a lump sum — ProcessCallbackAsync fills the anchor, then PaymentDistributionService's
                    // arrears loop settles the remaining rows oldest-first (same set as this query).
                    payment = duePayments[0];
                    if (duePayments.Count > 1)
                        arrearsLumpSum = duePayments.Sum(p => p.Balance);
                }
            }

            var distributionAmount = dto.Amount ?? arrearsLumpSum;

            // Final check on what this push would actually charge (excluding service charge), and never anchor
            // on a row after the vacate month.
            if (activeVacate != null && vacateOwed != null)
            {
                var charge = distributionAmount ?? (payment.Balance > 0 ? payment.Balance : payment.Amount);
                if (charge > vacateOwed.Total
                    || IsAfterMonth(payment.Year, payment.Month, activeVacate.VacateYear, activeVacate.VacateMonth))
                    return VacateCapExceeded(vacateOwed);
            }

            await _paymentService.EnsureServiceChargeAsync(payment, distributionAmount ?? (payment.Balance > 0 ? payment.Balance : payment.Amount));
            decimal? actualChargeAmount = null;
            if (distributionAmount.HasValue)
            {
                var serviceCharge = payment.ServiceChargeAmount ?? 0m;
                actualChargeAmount = distributionAmount.Value + serviceCharge;
                payment.RequestedDistributionAmount = distributionAmount.Value;
                payment.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }

            var stkResponse = await _paymentService.InitiatePaymentAsync(payment.Id, dto.PhoneNumber, actualChargeAmount, StaffUserId());

            return Ok(new
            {
                success = true,
                message = "Payment initiated. Please check your phone.",
                data = new
                {
                    paymentId = payment.Id,
                    checkoutRequestId = stkResponse.CheckoutRequestID,
                    merchantRequestId = stkResponse.MerchantRequestID,
                    amount = actualChargeAmount ?? payment.Amount,
                    rentAmount = payment.RentAmount,
                    depositAmount = payment.DepositAmount,
                    serviceChargeAmount = payment.ServiceChargeAmount
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initiate payment");
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    // POST /api/payments/mark-timeout/{checkoutRequestId} — explicitly mark a stuck/timed-out payment as failed
    [HttpPost("mark-timeout/{checkoutRequestId}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Agent")]
    public async Task<IActionResult> MarkPaymentTimeout(string checkoutRequestId)
    {
        var attempt = await _context.PaymentCheckoutAttempts
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);
        if (attempt == null)
            return NotFound(new { success = false, message = "Checkout attempt not found." });

        // An agent may only touch payments for flats assigned to them.
        if (User.IsInRole("Agent"))
        {
            var me = Guid.TryParse(User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier), out var g) ? g : Guid.Empty;
            var allowed = await _context.Payments.AnyAsync(p => p.Id == attempt.PaymentId
                && _context.AgentFlats.Any(a => a.AgentId == me && a.FlatId == p.FlatId));
            if (!allowed) return Forbid();
        }

        if (attempt.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing)
        {
            // The screen stopped waiting. That is NOT a failure: M-Pesa has not answered and the customer may still pay.
            attempt.AttemptStatus = ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed;
            attempt.ResultDesc = "Still confirming with M-Pesa (the screen stopped waiting)";
            // ProcessedAt stays null — reserved for a real M-Pesa answer, which may still arrive.
            await _context.SaveChangesAsync();
        }

        var payment = await _context.Payments.FirstOrDefaultAsync(p => p.Id == attempt.PaymentId);
        return Ok(new { success = true, attemptStatus = attempt.AttemptStatus, paymentStatus = payment?.PaymentStatus.ToString() });
    }

    // POST /api/payments/retry/{paymentId} — retry a failed/cancelled payment
    [HttpPost("retry/{paymentId:guid}")]
    [ShmsBackend.Api.Helpers.Idempotent]
    [EnableRateLimiting("payment")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary")]
    public async Task<IActionResult> RetryPayment(Guid paymentId, [FromBody] RetryPaymentDto dto)
    {
        try
        {
            var payment = await _context.Payments.FindAsync(paymentId);
            if (payment == null)
                return NotFound(new { success = false, message = "Payment not found." });

            if (payment.PaymentStatus == PaymentTransactionStatus.Paid)
                return BadRequest(new { success = false, message = "Payment is already completed." });

            using var tenantLock = await ShmsBackend.Api.Helpers.TenantPaymentLock.AcquireAsync(payment.TenantId);

            // Checked before the row is reset below — clearing CheckoutRequestId/RequestedDistributionAmount under a
            // push that's still in flight would misroute its callback.
            var (openSince, liveSince, askedSince) = ShmsBackend.Api.Services.Payment.AttemptStatuses.BlocksNewPromptSql(DateTime.UtcNow);
            var existingProcessing = await _context.PaymentCheckoutAttempts
                .Where(a => a.ProcessedAt == null && a.CreatedAt > openSince && a.Payment!.TenantId == payment.TenantId && !a.Payment.IsDeleted
                         && (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.PaidAtMpesa
                             || (a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed && a.ResultDesc == ShmsBackend.Api.Services.Payment.CallbackLogMarks.Held)
                             || ((a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Processing || a.AttemptStatus == ShmsBackend.Api.Services.Payment.AttemptStatuses.Unconfirmed) && (a.CreatedAt > liveSince || (a.CreatedAt > askedSince && (a.ResultDesc == null || a.ResultDesc != ShmsBackend.Api.Services.Payment.CallbackLogMarks.NoAnswer))))))
                .FirstOrDefaultAsync();
            if (existingProcessing != null)
                return BadRequest(new { success = false, stillConfirming = true, message = "A payment for this tenant is still being confirmed with M-Pesa. Do not send another prompt. Check Reconciliation if it stays unresolved." });

            // Money always settles the oldest month still owing first. A retry on a later month while an older one is owing
            // would skip it, so it is refused; "Pay" anchors on the oldest month and carries any extra forward.
            if (!payment.IsInitialPayment)
            {
                var olderOwing = await _context.Payments
                    .Where(p => p.TenantId == payment.TenantId && p.HouseId == payment.HouseId && p.TenancyCycle == payment.TenancyCycle
                             && p.Id != payment.Id && p.Balance > 0 && !p.IsDeleted
                             && (p.Year < payment.Year || (p.Year == payment.Year && p.Month < payment.Month)))
                    .OrderBy(p => p.Year).ThenBy(p => p.Month)
                    .Select(p => new { p.Year, p.Month })
                    .FirstOrDefaultAsync();
                if (olderOwing != null)
                    return BadRequest(new
                    {
                        success = false,
                        errorType = "OlderMonthOwing",
                        message = $"{new DateTime(olderOwing.Year, olderOwing.Month, 1):MMMM yyyy} is still owing. Payments settle the oldest month first, so use Pay for this tenant instead of retrying a later month."
                    });
            }

            var activeVacate = await _paymentService.GetActiveApprovedVacateRequestAsync(payment.TenantId);
            if (activeVacate != null
                && IsAfterMonth(payment.Year, payment.Month, activeVacate.VacateYear, activeVacate.VacateMonth))
                return BadRequest(new
                {
                    success = false,
                    errorType = "VacateCapExceeded",
                    message = $"This payment is for {new DateTime(payment.Year, payment.Month, 1):MMMM yyyy}, after the tenant's approved vacate month ({new DateTime(activeVacate.VacateYear, activeVacate.VacateMonth, 1):MMMM yyyy}). It can't be retried."
                });

            payment.PaymentStatus = PaymentTransactionStatus.Pending;
            payment.CheckoutRequestId = null;
            payment.MerchantRequestId = null;
            payment.MpesaResultCode = null;
            payment.MpesaResultDesc = null;
            // Retry never sends an override amount, so no earlier lump-sum/advance intent applies to it.
            payment.RequestedDistributionAmount = null;
            payment.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            var stkResponse = await _paymentService.InitiatePaymentAsync(paymentId, dto.PhoneNumber, null, StaffUserId());

            return Ok(new
            {
                success = true,
                message = "Payment retry initiated. Please check your phone.",
                data = new
                {
                    paymentId,
                    checkoutRequestId = stkResponse.CheckoutRequestID,
                    merchantRequestId = stkResponse.MerchantRequestID
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry payment {PaymentId}", paymentId);
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    // POST /api/payments/mpesa/callback/{secret} — M-Pesa callback. Safaricom doesn't sign callbacks, so the URL itself
    // carries a secret (Mpesa:CallbackSecret) and a "success" is double-checked with M-Pesa before any money is applied.
    [HttpPost("mpesa/callback/{secret}")]
    [EnableRateLimiting("callback")]
    [AllowAnonymous]
    public async Task<IActionResult> MpesaCallback(string secret, [FromBody] MpesaCallback callback)
    {
        if (!_mpesaService.IsValidCallbackSecret(secret))
        {
            _logger.LogWarning("Rejected an M-Pesa callback with a missing or wrong secret");
            return NotFound();
        }

        // Keep a copy of the callback as received, so reconciliation can apply it again if processing fails below.
        ShmsBackend.Data.Models.Entities.MpesaCallbackLog? callbackLog = null;
        try
        {
            callbackLog = new ShmsBackend.Data.Models.Entities.MpesaCallbackLog
            {
                CheckoutRequestId = CapText(callback.Body.stkCallback.CheckoutRequestID, 100),
                ResultCode = callback.Body.stkCallback.ResultCode,
                RawJson = System.Text.Json.JsonSerializer.Serialize(callback)
            };
            _context.MpesaCallbackLogs.Add(callbackLog);
            await _context.SaveChangesAsync();
        }
        catch (Exception logEx)
        {
            _logger.LogError(logEx, "Could not store the M-Pesa callback copy");
            // A failed insert must not stay queued on the context, or the payment's own save below would retry it and fail too.
            if (callbackLog != null) _context.Entry(callbackLog).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
            callbackLog = null;
        }

        try
        {
            _logger.LogInformation("M-Pesa callback received: {ResultCode}",
                callback.Body.stkCallback.ResultCode);

            if (callback.Body.stkCallback.ResultCode == 0)
            {
                var confirmed = await _mpesaService.ConfirmSuccessAsync(callback.Body.stkCallback.CheckoutRequestID);
                if (confirmed == false)
                {
                    _logger.LogWarning(
                        "M-Pesa callback claimed success for {CheckoutRequestId} but M-Pesa's own status says it did not succeed — ignored",
                        callback.Body.stkCallback.CheckoutRequestID);
                    // Mark the stored copy as rejected, so reconciliation never applies it later.
                    if (callbackLog != null)
                    {
                        try { callbackLog.Error = CallbackLogMarks.Rejected; await _context.SaveChangesAsync(); }
                        catch (Exception markEx) { _logger.LogError(markEx, "Could not mark the stored callback as rejected"); }
                    }
                    return Ok(new { ResultCode = 0, ResultDesc = "Accepted" });
                }
                if (confirmed == null)
                {
                    // No definite answer from M-Pesa in time: the callback alone is never enough to apply money. It is kept
                    // as "held"; the automatic check records the payment from our stored amount once M-Pesa confirms it was
                    // paid (and takes the receipt from this held copy), or reconciliation applies it after its own check.
                    _logger.LogWarning(
                        "Could not confirm {CheckoutRequestId} with M-Pesa's status query; the callback is held until M-Pesa confirms it",
                        callback.Body.stkCallback.CheckoutRequestID);
                    if (callbackLog != null)
                    {
                        try { callbackLog.Error = CallbackLogMarks.Held; await _context.SaveChangesAsync(); }
                        catch (Exception markEx) { _logger.LogError(markEx, "Could not mark the stored callback as held"); }
                    }
                    // The PIN was entered, so the payment screen stops saying "check your phone": it says we are confirming with
                    // M-Pesa and will notify them, so they can leave the page. The automatic check picks Unconfirmed prompts up.
                    try
                    {
                        var heldCid = callback.Body.stkCallback.CheckoutRequestID;
                        await _context.PaymentCheckoutAttempts.IgnoreQueryFilters()
                            .Where(a => a.CheckoutRequestId == heldCid && a.ProcessedAt == null && a.AttemptStatus == AttemptStatuses.Processing)
                            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.Unconfirmed).SetProperty(a => a.ResultDesc, CallbackLogMarks.Held));
                        await _context.ComplaintCheckoutAttempts
                            .Where(a => a.CheckoutRequestId == heldCid && a.ProcessedAt == null && a.AttemptStatus == AttemptStatuses.Processing)
                            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.Unconfirmed).SetProperty(a => a.ResultDesc, CallbackLogMarks.Held));
                        await _context.VacateCheckoutAttempts
                            .Where(a => a.CheckoutRequestId == heldCid && a.ProcessedAt == null && a.AttemptStatus == AttemptStatuses.Processing)
                            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.Unconfirmed).SetProperty(a => a.ResultDesc, CallbackLogMarks.Held));
                    }
                    catch (Exception holdEx) { _logger.LogError(holdEx, "Could not mark the prompt as being confirmed"); }
                    return Ok(new { ResultCode = 0, ResultDesc = "Accepted" });
                }
            }

            await _paymentService.ProcessCallbackAsync(callback);
            if (callbackLog != null)
            {
                try { callbackLog.Applied = true; callbackLog.AppliedAt = DateTime.UtcNow; await _context.SaveChangesAsync(); }
                catch (Exception markEx) { _logger.LogError(markEx, "Could not mark the stored callback as applied"); }
            }

            // A leaving tenant whose last balance this payment just cleared moves to Vacated right away
            // (no wait for the 15-minute sweep). No-op for everyone else.
            try
            {
                var checkoutId = callback.Body.stkCallback.CheckoutRequestID;
                var paidTenantId = await _context.PaymentCheckoutAttempts
                    .Where(a => a.CheckoutRequestId == checkoutId && a.Payment != null)
                    .Select(a => (Guid?)a.Payment!.TenantId)
                    .FirstOrDefaultAsync();
                if (paidTenantId.HasValue)
                    await _vacateClosureService.TryCloseForTenantAsync(paidTenantId.Value);
            }
            catch (Exception closeEx)
            {
                _logger.LogError(closeEx, "Post-payment vacate closure check failed");
            }

            return Ok(new { ResultCode = 0, ResultDesc = "Accepted" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing M-Pesa callback");
            if (callbackLog != null)
            {
                try
                {
                    _context.ChangeTracker.Clear();
                    var stored = await _context.MpesaCallbackLogs.FirstOrDefaultAsync(l => l.Id == callbackLog.Id);
                    if (stored != null) { stored.Error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message; await _context.SaveChangesAsync(); }
                }
                catch { /* best effort */ }
            }
            return Ok(new { ResultCode = 0, ResultDesc = "Accepted" });
        }
    }

    private static string CapText(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// GET /api/payments/open-prompt?tenantId= | complaintId= | vacateRequestId= | settlementId=
    /// The newest M-Pesa prompt that is still being confirmed (it blocks a new one) for a tenant's rent, a complaint charge
    /// or a vacate settlement, so a payment screen that was closed or reloaded can show it again instead of an empty form.
    /// Returns only the prompt id; its status comes from the usual status endpoint. Same access rules as those screens:
    /// a tenant only their own, a landlord only their tenants, an agent only flats they are assigned to, staff any.
    /// </summary>
    [HttpGet("open-prompt")]
    [Authorize]
    public async Task<IActionResult> GetOpenPrompt([FromQuery] Guid? tenantId, [FromQuery] Guid? complaintId,
        [FromQuery] Guid? vacateRequestId, [FromQuery] Guid? settlementId)
    {
        if (new[] { tenantId, complaintId, vacateRequestId, settlementId }.Count(x => x.HasValue) != 1)
            return BadRequest(new { success = false, message = "Give exactly one of tenantId, complaintId, vacateRequestId or settlementId." });

        var role = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        var me = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var myId) ? myId : Guid.Empty;
        var now = DateTime.UtcNow;
        var openSince = now - AttemptStatuses.OpenWindow;
        string? checkout = null;

        async Task<bool> MaySee(Guid ownerTenantId, Guid landlordId, Guid flatId) => role switch
        {
            "Tenant" => ownerTenantId == me,
            "Landlord" => landlordId == me,
            "Agent" => await _context.AgentFlats.AnyAsync(a => a.AgentId == me && a.FlatId == flatId),
            "SuperAdmin" or "Admin" or "Secretary" or "Manager" or "Accountant" => true,
            _ => false
        };

        if (tenantId.HasValue)
        {
            var t = await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == tenantId.Value)
                .Select(x => new { x.Id, FlatId = x.House != null ? x.House.FlatId : Guid.Empty, LandlordId = x.House != null && x.House.Flat != null ? x.House.Flat.LandlordId : Guid.Empty })
                .FirstOrDefaultAsync();
            if (t == null) return NotFound(new { success = false, message = "Tenant not found." });
            if (!await MaySee(t.Id, t.LandlordId, t.FlatId)) return Forbid();
            var a = await _context.PaymentCheckoutAttempts.AsNoTracking()
                .Where(x => x.ProcessedAt == null && x.CreatedAt > openSince && x.Payment!.TenantId == t.Id && !x.Payment.IsDeleted
                            && (x.AttemptStatus == AttemptStatuses.Processing || x.AttemptStatus == AttemptStatuses.Unconfirmed || x.AttemptStatus == AttemptStatuses.PaidAtMpesa))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.CheckoutRequestId, x.AttemptStatus, x.ResultDesc, x.ProcessedAt, x.CreatedAt }).FirstOrDefaultAsync();
            if (a != null && AttemptStatuses.BlocksNewPrompt(a.AttemptStatus, a.ResultDesc, a.ProcessedAt, a.CreatedAt, now)) checkout = a.CheckoutRequestId;
        }
        else if (complaintId.HasValue)
        {
            var c = await _context.Complaints.AsNoTracking().Where(x => x.Id == complaintId.Value)
                .Select(x => new { x.TenantId, x.LandlordId, x.FlatId }).FirstOrDefaultAsync();
            if (c == null) return NotFound(new { success = false, message = "Complaint not found." });
            if (!await MaySee(c.TenantId, c.LandlordId, c.FlatId)) return Forbid();
            var a = await _context.ComplaintCheckoutAttempts.AsNoTracking()
                .Where(x => x.ComplaintId == complaintId.Value && x.ProcessedAt == null && x.CreatedAt > openSince
                            && (x.AttemptStatus == AttemptStatuses.Processing || x.AttemptStatus == AttemptStatuses.Unconfirmed || x.AttemptStatus == AttemptStatuses.PaidAtMpesa))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.CheckoutRequestId, x.AttemptStatus, x.ResultDesc, x.ProcessedAt, x.CreatedAt }).FirstOrDefaultAsync();
            if (a != null && AttemptStatuses.BlocksNewPrompt(a.AttemptStatus, a.ResultDesc, a.ProcessedAt, a.CreatedAt, now)) checkout = a.CheckoutRequestId;
        }
        else
        {
            var settlements = await _context.VacateSettlements.AsNoTracking()
                .Where(x => !x.IsVoided && (settlementId.HasValue ? x.Id == settlementId.Value : x.VacateRequestId == vacateRequestId!.Value))
                .Select(x => new { x.Id, x.TenantId, x.LandlordId, x.FlatId }).ToListAsync();
            if (settlements.Count == 0)
                return Ok(new { success = true, data = (object?)null });
            if (!await MaySee(settlements[0].TenantId, settlements[0].LandlordId, settlements[0].FlatId)) return Forbid();
            var ids = settlements.Select(x => x.Id).ToList();
            var a = await _context.VacateCheckoutAttempts.AsNoTracking()
                .Where(x => ids.Contains(x.VacateSettlementId) && x.ProcessedAt == null && x.CreatedAt > openSince
                            && (x.AttemptStatus == AttemptStatuses.Processing || x.AttemptStatus == AttemptStatuses.Unconfirmed || x.AttemptStatus == AttemptStatuses.PaidAtMpesa))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.CheckoutRequestId, x.AttemptStatus, x.ResultDesc, x.ProcessedAt, x.CreatedAt }).FirstOrDefaultAsync();
            if (a != null && AttemptStatuses.BlocksNewPrompt(a.AttemptStatus, a.ResultDesc, a.ProcessedAt, a.CreatedAt, now)) checkout = a.CheckoutRequestId;
        }

        return Ok(new { success = true, data = checkout == null ? null : new { checkoutRequestId = checkout } });
    }

    // GET /api/payments/status/{checkoutRequestId} — poll payment status
    [HttpGet("status/{checkoutRequestId}")]
    [Authorize]
    public async Task<IActionResult> GetPaymentStatus(string checkoutRequestId)
    {
        try
        {
            var role = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
            var forStaff = role != "Tenant";
            var attempt = await _context.PaymentCheckoutAttempts
                .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

            if (attempt == null)
            {
                // The attempt row is saved before the prompt id is handed out, so a missing row is an unknown id.
                // Answer "still waiting" without asking M-Pesa: an unknown id must not let any signed-in user
                // trigger M-Pesa queries. The background check settles real prompts on its own.
                var waiting = PaymentAttemptOutcome.View(AttemptStatuses.Processing, null, DateTime.UtcNow, DateTime.UtcNow, null, forStaff);
                return Ok(new { success = true, data = new { attemptStatus = AttemptStatuses.Processing, outcome = waiting } });
            }

            var payment = await _context.Payments
                .FirstOrDefaultAsync(p => p.Id == attempt.PaymentId);
            if (payment == null)
                return NotFound(new { success = false, message = "Payment not found." });

            // Only the people allowed to see this payment may read its status.
            var me = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var myId) ? myId : Guid.Empty;
            if (role == "Tenant" && payment.TenantId != me) return Forbid();
            if (role == "Landlord" && payment.LandlordId != me) return Forbid();
            if (role == "Agent" && !await _context.AgentFlats.AnyAsync(a => a.AgentId == me && a.FlatId == payment.FlatId)) return Forbid();

            var outcome = PaymentAttemptOutcome.View(attempt.AttemptStatus, attempt.ResultCode, attempt.CreatedAt, DateTime.UtcNow,
                payment.MpesaReceiptNumber, forStaff, attempt.ResultDesc);

            return Ok(new
            {
                success = true,
                data = new
                {
                    attemptStatus = attempt.AttemptStatus,
                    resultCode = attempt.ResultCode,
                    resultDesc = attempt.ResultDesc,
                    paymentStatus = RowStatus.Shown(payment.PaymentStatus, payment.Balance, payment.DueDate),
                    paymentId = payment.Id,
                    amountPaid = payment.AmountPaid,
                    balance = payment.Balance,
                    // The rent part of THIS prompt (what was asked for, without the service charge), so a screen that
                    // picked the prompt up after a reload can say how much this payment was.
                    promptAmount = attempt.RequestedAmount.HasValue
                        ? attempt.RequestedAmount.Value - (attempt.ServiceChargeAmount ?? 0m)
                        : (decimal?)null,
                    mpesaReceiptNumber = payment.MpesaReceiptNumber,
                    outcome
                }
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    // GET /api/payments/tenant/{tenantId} — get payment history for a tenant
    [HttpGet("tenant/{tenantId:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetTenantPayments(Guid tenantId)
    {
        var payments = await _paymentService.GetTenantPaymentHistoryAsync(tenantId);
        var charges = await PromptCharges.ByRowAsync(_context.Payments, _context.PaymentCheckoutAttempts, payments.Select(p => p.Id).ToList());
        return Ok(new
        {
            success = true,
            data = payments.Select(p => new
            {
                p.Id,
                p.Amount,
                p.AmountPaid,
                p.Balance,
                p.RentAmount,
                p.DepositAmount,
                ServiceChargeAmount = charges.GetValueOrDefault(p.Id),
                p.CreditApplied,
                Status = RowStatus.Shown(p.PaymentStatus, p.Balance, p.DueDate),
                Type = p.PaymentType.ToString(),
                Method = p.PaymentMethod?.ToString(),
                p.MpesaReceiptNumber,
                p.RedemptionReference,
                p.PhoneNumber,
                p.DueDate,
                p.PaidAt,
                p.Month,
                p.Year,
                p.IsInitialPayment,
                p.Description,
                p.RetryCount,
                p.CreatedAt
            })
        });
    }

    // GET /api/payments/house/{houseId} — get payment history for a house
    [HttpGet("house/{houseId:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetHousePayments(Guid houseId)
    {
        var payments = await _paymentService.GetHousePaymentHistoryAsync(houseId);
        var charges = await PromptCharges.ByRowAsync(_context.Payments, _context.PaymentCheckoutAttempts, payments.Select(p => p.Id).ToList());
        return Ok(new
        {
            success = true,
            data = payments.Select(p => new
            {
                p.Id,
                p.Amount,
                p.AmountPaid,
                p.Balance,
                p.RentAmount,
                ServiceChargeAmount = charges.GetValueOrDefault(p.Id),
                Status = RowStatus.Shown(p.PaymentStatus, p.Balance, p.DueDate),
                Type = p.PaymentType.ToString(),
                Method = p.PaymentMethod.ToString(),
                p.MpesaReceiptNumber,
                p.RedemptionReference,
                p.DueDate,
                p.PaidAt,
                p.Month,
                p.Year,
                p.IsInitialPayment,
                TenantName = p.Tenant != null
                    ? $"{p.Tenant.FirstName} {p.Tenant.LastName}"
                    : null,
                p.CreatedAt
            })
        });
    }

    // GET /api/payments/house/{houseId}/summary — payment summary for house modal
    [HttpGet("house/{houseId:guid}/summary")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant,Landlord,Agent")]
    public async Task<IActionResult> GetHousePaymentSummary(Guid houseId)
    {
        if (User.IsInRole("Agent"))
        {
            var agentIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(agentIdStr, out var agentId))
                return Unauthorized();

            var house = await _context.Houses.FindAsync(houseId);
            if (house == null)
                return BadRequest(new { success = false, message = "House not found." });

            var authorized = await _context.AgentFlats
                .AnyAsync(af => af.AgentId == agentId && af.FlatId == house.FlatId);
            if (!authorized)
                return StatusCode(403, new { success = false, message = "You are not authorized to view this house's payment summary." });
        }
        var currentTenant = await _context.Tenants
            .FirstOrDefaultAsync(t => t.HouseId == houseId);

        var paymentsQuery = _context.Payments
            .Include(p => p.Tenant)
            .Where(p => p.HouseId == houseId);

        paymentsQuery = currentTenant != null
            ? paymentsQuery.Where(p => p.TenantId == currentTenant.Id && p.TenancyCycle == currentTenant.TenancyCycle)
            : paymentsQuery.Where(p => false);

        var payments = await paymentsQuery
            .OrderByDescending(p => p.Year).ThenByDescending(p => p.Month)
            .Select(p => new {
                p.Id,
                p.Amount,
                p.AmountPaid,
                p.Balance,
                Status = RowStatus.Shown(p.PaymentStatus, p.Balance, p.DueDate),
                Type = p.PaymentType.ToString(),
                Method = p.PaymentMethod.ToString(),
                p.MpesaReceiptNumber,
                p.RedemptionReference,
                p.DueDate,
                p.PaidAt,
                p.Month,
                p.Year,
                p.IsInitialPayment,
                TenantName = p.Tenant != null
                    ? $"{p.Tenant.FirstName} {p.Tenant.LastName}"
                    : null,
                p.CreatedAt
            })
            .ToListAsync();

        var summary = new
        {
            TenantId = currentTenant?.Id,
            TenantName = currentTenant != null
                ? $"{currentTenant.FirstName} {currentTenant.LastName}"
                : null,
            TenantPhoneNumber = currentTenant?.PhoneNumber,
            TotalCollected = payments.Where(p => p.Status is "Paid" or "PartiallyPaid" or "Overdue")
                .Sum(p => p.AmountPaid),
            // Pending = owed on months not yet past their due date; overdue = owed on months past it, part-paid or not.
            TotalPending = payments.Where(p => (p.Status == "Pending" || p.Status == "PartiallyPaid") && p.DueDate >= ShmsBackend.Api.Utilities.Eat.Today)
                .Sum(p => (decimal)p.Balance),
            TotalOverdue = payments.Where(p => p.Status == "Overdue"
                    || ((p.Status == "Pending" || p.Status == "PartiallyPaid") && p.DueDate < ShmsBackend.Api.Utilities.Eat.Today))
                .Sum(p => (decimal)p.Balance),
            PaymentCount = payments.Count,
            Payments = payments
        };

        // With an approved vacate, also show what the tenant can still pay through the vacate month.
        // Without one, the response stays exactly as before.
        var activeVacate = currentTenant == null
            ? null
            : await _paymentService.GetActiveApprovedVacateRequestAsync(currentTenant.Id);
        if (activeVacate != null && activeVacate.HouseId == houseId)
        {
            var vacateOwed = await _paymentService.GetOwedThroughMonthAsync(
                currentTenant!.Id, activeVacate.HouseId, activeVacate.TenancyCycle, activeVacate.VacateMonth, activeVacate.VacateYear);
            // Same as InitiatePayment: a tenant already settling their move-out can only be charged what is overdue,
            // so pay on behalf never shows more than the server will take (2 Jan 2027).
            if (currentTenant.TenantStatus == ShmsBackend.Data.Models.Enums.TenantStatus.SettlingVacate)
            {
                vacateOwed.Remaining = 0m;
                vacateOwed.Total = vacateOwed.Overdue;
            }
            return Ok(new
            {
                success = true,
                data = new
                {
                    summary.TenantId,
                    summary.TenantName,
                    summary.TenantPhoneNumber,
                    summary.TotalCollected,
                    summary.TotalPending,
                    summary.TotalOverdue,
                    summary.PaymentCount,
                    summary.Payments,
                    VacateOwed = vacateOwed
                }
            });
        }

        return Ok(new { success = true, data = summary });
    }

    [HttpGet("all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetAllPayments(
        [FromQuery] string? status,
        [FromQuery] string? type,
        [FromQuery] Guid? flatId,
        [FromQuery] Guid? houseId,
        [FromQuery] Guid? tenantId,
        [FromQuery] string? method,
        [FromQuery] int? month,
        [FromQuery] int? year,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] decimal? minAmount,
        [FromQuery] decimal? maxAmount,
        [FromQuery] bool? isInitialPayment,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        var query = _context.Payments
            .Include(p => p.House)
            .ThenInclude(h => h!.Flat)
            .Include(p => p.Tenant)
            .AsQueryable();

        // Filter by the status the screen shows (an overdue month part-paid is both Overdue and Part paid).
        query = RowStatus.FilterShown(query, status);

        if (!string.IsNullOrEmpty(type) && Enum.TryParse<PaymentType>(type, out var pt))
            query = query.Where(p => p.PaymentType == pt);

        if (flatId.HasValue)
            query = query.Where(p => p.FlatId == flatId.Value);

        if (houseId.HasValue)
            query = query.Where(p => p.HouseId == houseId.Value);

        if (tenantId.HasValue)
            query = query.Where(p => p.TenantId == tenantId.Value);

        if (!string.IsNullOrEmpty(method) && Enum.TryParse<PaymentMethod>(method, out var pm))
            query = query.Where(p => p.PaymentMethod == pm);

        if (month.HasValue)
            query = query.Where(p => p.Month == month.Value);

        if (year.HasValue)
            query = query.Where(p => p.Year == year.Value);

        if (fromDate.HasValue)
            query = query.Where(p => p.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(p => p.CreatedAt <= toDate.Value);

        if (minAmount.HasValue)
            query = query.Where(p => p.Amount >= minAmount.Value);

        if (maxAmount.HasValue)
            query = query.Where(p => p.Amount <= maxAmount.Value);

        if (isInitialPayment.HasValue)
            query = query.Where(p => p.IsInitialPayment == isInitialPayment.Value);

        // Free-text search — plain .Contains(), no explicit .ToLower(), matching the convention already
        // used by RewardTransactionQueryService/HouseController.GetAllListingStats (SQL Server's default
        // collation is case-insensitive, so this reads the same as those other search params). PaymentStatus
        // is excluded — it's an enum, not a string, and there's already a dedicated `status` exact-match
        // filter above; ToString().Contains() on an enum isn't reliably translatable by EF Core anyway.
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            query = query.Where(p =>
                (p.Tenant != null && (p.Tenant.FirstName.Contains(s) || p.Tenant.LastName.Contains(s) || (p.Tenant.FirstName + " " + p.Tenant.LastName).Contains(s) || p.Tenant.Email.Contains(s))) ||
                (p.House != null && (p.House.HouseNumber.Contains(s) || (p.House.Flat != null && p.House.Flat.FlatName.Contains(s)))) ||
                (p.MpesaReceiptNumber != null && p.MpesaReceiptNumber.Contains(s)) ||
                (p.RedemptionReference != null && p.RedemptionReference.Contains(s)));
        }

        // Row count and the four headline totals in one query (was five).
        var listTotals = await PaymentListTotals.ReadAsync(query, _context.PaymentCheckoutAttempts);
        var total = listTotals.Count;
        var totalCollected = listTotals.Collected;
        var totalPending = listTotals.Pending;
        var totalOverdue = listTotals.Overdue;
        var totalServiceCharge = listTotals.ServiceCharge;

        var pagedPayments = await query
            .OrderByDescending(p => p.PaidAt ?? p.CreatedAt)
            .ThenByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // Load tenant names ignoring soft-delete so deleted tenants still show their identity
        var tenantIds = pagedPayments.Select(p => p.TenantId).Distinct().ToList();
        var tenantLookup = await _context.Tenants
            .IgnoreQueryFilters()
            .Where(t => tenantIds.Contains(t.Id))
            .Select(t => new { t.Id, t.FirstName, t.LastName, t.Email })
            .ToDictionaryAsync(t => t.Id);
        // Service charge per row = what its successful prompts collected (a month paid in parts has several).
        var pagedCharges = await PromptCharges.ByRowAsync(_context.Payments, _context.PaymentCheckoutAttempts,
            pagedPayments.Select(p => p.Id).ToList());

        var payments = pagedPayments.Select(p =>
        {
            tenantLookup.TryGetValue(p.TenantId, out var tenant);
            return new
            {
                p.Id,
                p.Amount,
                p.AmountPaid,
                p.Balance,
                p.RentAmount,
                p.DepositAmount,
                ServiceChargeAmount = pagedCharges.GetValueOrDefault(p.Id),
                p.CreditApplied,
                Status = RowStatus.Shown(p.PaymentStatus, p.Balance, p.DueDate),
                Type = p.PaymentType.ToString(),
                Method = p.PaymentMethod.ToString(),
                p.MpesaReceiptNumber,
                p.RedemptionReference,
                p.PhoneNumber,
                p.DueDate,
                p.PaidAt,
                p.Month,
                p.Year,
                p.IsInitialPayment,
                p.RetryCount,
                p.CreatedAt,
                TenantName = tenant != null ? $"{tenant.FirstName} {tenant.LastName}" : null,
                TenantEmail = tenant?.Email,
                HouseNumber = p.House != null ? p.House.HouseNumber : null,
                FlatName = p.House != null && p.House.Flat != null
                    ? p.House.Flat.FlatName : null,
                p.HouseId,
                p.FlatId,
                p.TenantId
            };
        }).ToList();

        return Ok(new
        {
            success = true,
            data = payments,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)total / pageSize),
            totals = new { totalCollected, totalPending, totalOverdue, totalServiceCharge }
        });
    }

    // GET /api/payments/years — distinct years present in Payments table
    [HttpGet("years")]
    [Authorize]
    public async Task<IActionResult> GetAvailableYears()
    {
        var years = await _context.Payments.Select(p => p.Year).Distinct().OrderByDescending(y => y).ToListAsync();
        var currentYear = ShmsBackend.Api.Utilities.Eat.Now.Year;
        if (!years.Contains(currentYear)) years.Insert(0, currentYear);
        years = years.OrderByDescending(y => y).ToList();
        return Ok(new { success = true, years });
    }

    // GET /api/payments/service-charges — get service charge settings
    [HttpGet("service-charges")]
    [Authorize]
    public async Task<IActionResult> GetServiceCharges()
    {
        var settings = await _context.ServiceChargeSettings
            .Where(s => s.IsActive)
            .OrderBy(s => s.MinRent)
            .ToListAsync();

        return Ok(new { success = true, data = settings });
    }

    // POST /api/payments/service-charges — create service charge setting
    [HttpPost("service-charges")]
    [Authorize(Roles = "SuperAdmin,Admin,Accountant")]
    public async Task<IActionResult> CreateServiceCharge([FromBody] ServiceChargeDto dto)
    {
        var setting = new Data.Models.Entities.ServiceChargeSetting
        {
            MinRent = dto.MinRent,
            MaxRent = dto.MaxRent,
            ServiceCharge = dto.ServiceCharge,
            Description = dto.Description,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        await _context.ServiceChargeSettings.AddAsync(setting);
        await _context.SaveChangesAsync();
        return Ok(new { success = true, data = setting });
    }

    // PUT /api/payments/service-charges/{id} — update service charge setting
    [HttpPut("service-charges/{id:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Accountant")]
    public async Task<IActionResult> UpdateServiceCharge(Guid id, [FromBody] ServiceChargeDto dto)
    {
        var setting = await _context.ServiceChargeSettings.FindAsync(id);
        if (setting == null) return NotFound(new { success = false, message = "Not found." });

        setting.MinRent = dto.MinRent;
        setting.MaxRent = dto.MaxRent;
        setting.ServiceCharge = dto.ServiceCharge;
        setting.Description = dto.Description;
        setting.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return Ok(new { success = true, data = setting });
    }

    // DELETE /api/payments/service-charges/{id} — delete service charge setting
    [HttpDelete("service-charges/{id:guid}")]
    [Authorize(Roles = "SuperAdmin,Admin,Accountant")]
    public async Task<IActionResult> DeleteServiceCharge(Guid id)
    {
        var setting = await _context.ServiceChargeSettings.FindAsync(id);
        if (setting == null) return NotFound(new { success = false, message = "Not found." });

        setting.IsDeleted = true;
        setting.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return Ok(new { success = true, message = "Deleted." });
    }

    [HttpGet("{id}/applications")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetPaymentApplications(Guid id)
    {
        var applications = await _context.PaymentApplications
            .Where(a => a.PaymentId == id)
            .OrderBy(a => a.AppliedAt)
            .Select(a => new
            {
                a.Id,
                // a payment recorded before its receipt arrived (receipt to follow) has no number yet
                MpesaReceiptNumber = a.MpesaReceiptNumber == "" ? "Receipt to follow" : a.MpesaReceiptNumber,
                a.AmountApplied,
                a.AppliedAt
            })
            .ToListAsync();
        // Points redeemed on this month are part of what was paid, so they are listed with the receipts.
        // read the plain columns, then build the line here (a constant id in the database query does not read back)
        var pointsRow = await _context.Payments.Where(p => p.Id == id && p.RedemptionReference != null && p.PointsApplied > 0)
            .Select(p => new { p.RedemptionReference, p.PointsApplied, p.PaidAt, p.UpdatedAt })
            .FirstOrDefaultAsync();
        if (pointsRow != null)
        {
            // when the points were redeemed (the month's PaidAt moves on with every later M-Pesa payment)
            var redeemedAt = await _context.RewardTransactions
                .Where(t => t.RedemptionReference == pointsRow.RedemptionReference && t.TransactionType == "Redeemed")
                .Select(t => (DateTime?)t.CreatedAt).FirstOrDefaultAsync();
            applications.Add(new
            {
                Id = Guid.Empty,
                MpesaReceiptNumber = $"{pointsRow.RedemptionReference} (points)",
                AmountApplied = pointsRow.PointsApplied!.Value,
                AppliedAt = redeemedAt ?? pointsRow.PaidAt ?? pointsRow.UpdatedAt
            });
            applications = applications.OrderBy(a => a.AppliedAt).ToList();
        }

        return Ok(new { success = true, data = applications });
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> DeletePayment(Guid id)
    {
        var payment = await _context.Payments.FindAsync(id);
        if (payment == null)
            return NotFound(new { success = false, message = "Payment not found." });

        payment.IsDeleted = true;
        payment.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return Ok(new { success = true, message = "Payment deleted." });
    }

    // GET /api/payments/service-charges/all
    // Every service charge collected — rent payments, complaint charges and vacate settlements.
    // `source` = Rent | Complaint | Vacate filters by where the charge was collected.
    [HttpGet("service-charges/all")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetAllServiceChargesCollected(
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
        [FromQuery] string? search = null,
        [FromQuery] string? source = null)
    {
        if (!ServiceChargeQueryService.IsValidSource(source))
            return BadRequest(new { success = false, message = "source must be Rent, Complaint or Vacate." });

        var filters = new ServiceChargeFilters
        {
            TenantId = tenantId, HouseId = houseId, FlatId = flatId, Month = month, Year = year,
            FromDate = fromDate, ToDate = toDate, MinAmount = minAmount, MaxAmount = maxAmount,
            Source = source, Search = search
        };
        var all = await _serviceChargeQueryService.GetEntriesAsync(filters);

        // Per-source chips always show every source for the current filters, whichever source is selected.
        var forChips = string.IsNullOrWhiteSpace(source)
            ? all
            : await _serviceChargeQueryService.GetEntriesAsync(new ServiceChargeFilters
            {
                TenantId = tenantId, HouseId = houseId, FlatId = flatId, Month = month, Year = year,
                FromDate = fromDate, ToDate = toDate, MinAmount = minAmount, MaxAmount = maxAmount,
                Search = search
            });

        var total = all.Count;
        var totalServiceChargeCollected = all.Sum(e => e.ServiceChargeAmount);
        var bySource = forChips.GroupBy(e => e.Source)
            .ToDictionary(g => g.Key, g => new { count = g.Count(), amount = g.Sum(e => e.ServiceChargeAmount) });

        var payments = all.Skip((page - 1) * pageSize).Take(pageSize).Select(e => new
        {
            e.Id,
            source = e.Source,
            sourceLabel = e.SourceLabel,
            reference = e.Reference,
            tenantName = e.TenantName,
            houseNumber = e.HouseNumber,
            flatName = e.FlatName,
            e.Month,
            e.Year,
            rentAmount = e.BaseAmount,
            baseAmount = e.BaseAmount,
            e.ServiceChargeAmount,
            e.MpesaReceiptNumber,
            e.PaidAt
        }).ToList();

        return Ok(new
        {
            success = true,
            data = payments,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)total / pageSize),
            totals = new { totalServiceChargeCollected, bySource }
        });
    }

    // GET /api/payments/service-charges/years
    [HttpGet("service-charges/years")]
    [Authorize(Roles = "SuperAdmin,Admin,Secretary,Manager,Accountant")]
    public async Task<IActionResult> GetServiceChargeYears()
    {
        var years = await _serviceChargeQueryService.GetYearsAsync();

        return Ok(new { success = true, data = years });
    }
}

public class InitiatePaymentDto
{
    public Guid TenantId { get; set; }
    public Guid HouseId { get; set; }
    public string PhoneNumber { get; set; } = string.Empty;
    [WholeShillings] public decimal? Amount { get; set; }
}

public class RetryPaymentDto
{
    public string PhoneNumber { get; set; } = string.Empty;
}

public class ServiceChargeDto
{
    [WholeShillings(AllowZero = true)] public decimal MinRent { get; set; }
    [WholeShillings] public decimal MaxRent { get; set; }
    [WholeShillings(AllowZero = true)] public decimal ServiceCharge { get; set; }
    public string? Description { get; set; }
}
