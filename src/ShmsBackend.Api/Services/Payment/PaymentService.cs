using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Reward;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Models.Enums;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Api.Services.Payment;

public interface IPaymentService
{
    Task<PaymentRecord> CreateInitialPaymentAsync(Guid tenantId, Guid houseId, string phoneNumber);
    Task<(PaymentRecord? Payment, bool PastVacateMonth)> CreateAdvancePaymentRowAsync(Guid tenantId);
    Task<STKPushResponse> InitiatePaymentAsync(Guid paymentId, string phoneNumber, decimal? overrideAmount = null, Guid? initiatedByUserId = null);
    Task EnsureServiceChargeAsync(PaymentRecord payment, decimal? payingAmount = null);
    Task ProcessCallbackAsync(MpesaCallback callback);
    Task<STKQueryResponse> QueryPaymentStatusAsync(string checkoutRequestId);
    Task<List<PaymentRecord>> GetTenantPaymentHistoryAsync(Guid tenantId);
    Task<List<PaymentRecord>> GetHousePaymentHistoryAsync(Guid houseId);
    Task<PaymentRecord?> GetCurrentMonthPaymentAsync(Guid tenantId);
    Task<decimal> GetServiceChargeAsync(decimal rentAmount);
    Task GenerateMonthlyPaymentsAsync();
    Task CheckOverduePaymentsAsync();
    Task SendRentChangeRemindersAsync();
    Task<VacateSettlementResult> CalculateVacateSettlementAsync(Guid vacateRequestId);
    Task<decimal> GetForfeitableAdvanceAsync(Guid tenantId, Guid houseId, int tenancyCycle, int vacateMonth, int vacateYear, int depositMonthsCovered = 0);
    Task<VacateRequest?> GetActiveApprovedVacateRequestAsync(Guid tenantId);
    Task<VacateOwedBreakdown> GetOwedThroughMonthAsync(Guid tenantId, Guid houseId, int tenancyCycle, int throughMonth, int throughYear);
}

public class PaymentService : IPaymentService
{
    private readonly ShmsDbContext _context;
    private readonly IMpesaService _mpesaService;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly IFrontendUrlService _frontendUrlService;
    private readonly IAgreementService _agreementService;
    private readonly IPaymentDistributionService _distributionService;
    private readonly IRewardService _rewardService;
    private readonly ICacheHelper _cacheHelper;
    private readonly VacateOwedCalculator _vacateOwedCalculator;
    private readonly ILogger<PaymentService> _logger;
    private readonly ShmsBackend.Api.Services.Security.ISecurityEventService _securityEvents;

    public PaymentService(
        ShmsDbContext context,
        IMpesaService mpesaService,
        IEmailService emailService,
        INotificationService notificationService,
        IFrontendUrlService frontendUrlService,
        IAgreementService agreementService,
        IPaymentDistributionService distributionService,
        IRewardService rewardService,
        ICacheHelper cacheHelper,
        VacateOwedCalculator vacateOwedCalculator,
        ILogger<PaymentService> logger,
        ShmsBackend.Api.Services.Security.ISecurityEventService securityEvents)
    {
        _securityEvents = securityEvents;
        _context = context;
        _mpesaService = mpesaService;
        _emailService = emailService;
        _notificationService = notificationService;
        _frontendUrlService = frontendUrlService;
        _agreementService = agreementService;
        _distributionService = distributionService;
        _rewardService = rewardService;
        _cacheHelper = cacheHelper;
        _vacateOwedCalculator = vacateOwedCalculator;
        _logger = logger;
    }

    public async Task<decimal> GetServiceChargeAsync(decimal rentAmount)
    {
        var setting = await _context.ServiceChargeSettings
            .Where(s => s.IsActive && !s.IsDeleted &&
                        s.MinRent <= rentAmount && s.MaxRent >= rentAmount)
            .OrderBy(s => s.MinRent)
            .FirstOrDefaultAsync();
        return setting?.ServiceCharge ?? 0;
    }

    // Every M-Pesa push made through the system carries the platform service charge. A row that has none
    // stored (seeded/older rows, leaving-tenant arrears) is given the charge for its rent tier here, so the
    // STK amount is always rent + charge. Points-redeemed rows are never charged; rows with no matching
    // tier stay at 0. Saved by the caller.
    public async Task EnsureServiceChargeAsync(PaymentRecord payment, decimal? payingAmount = null)
    {
        // Every M-Pesa prompt carries the service charge for the amount it asks for, while a band covers that amount.
        // Only M-Pesa prompts come here (points redemptions never do), so a month that was partly paid with points
        // still gets the charge on its next prompt. (25 Dec 2026: a KES 1 prompt on a month with a redemption went out
        // without its KES 2 charge because a redemption on the row used to skip this.)
        payment.ServiceChargeAmount = await GetServiceChargeAsync(ServiceChargeBase(payment, payingAmount));
    }

    /// <summary>
    /// The amount the service charge band is looked up on: the typed amount for this prompt, otherwise what the row still
    /// owes. A per-transaction fee, recomputed on every push so a small payment never leaves a different charge behind
    /// for a later one on the same row. Nothing else on the row (a points redemption, an earlier receipt) changes it.
    /// </summary>
    public static decimal ServiceChargeBase(PaymentRecord payment, decimal? payingAmount)
    {
        if (payingAmount.HasValue && payingAmount.Value > 0m) return payingAmount.Value;
        return payment.Balance > 0m ? payment.Balance : payment.Amount;
    }

    public async Task<PaymentRecord> CreateInitialPaymentAsync(Guid tenantId, Guid houseId, string phoneNumber)
    {
        var tenant = await _context.Tenants
            .Include(t => t.House)
            .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == tenantId)
            ?? throw new Exception("Tenant not found");

        var house = await _context.Houses
            .Include(h => h.Flat)
            .FirstOrDefaultAsync(h => h.Id == houseId)
            ?? throw new Exception("House not found");

        var flat = house.Flat ?? throw new Exception("Flat not found");

        var existingInitial = await _context.Payments
            .Where(p => p.TenantId == tenantId
                && p.HouseId == houseId
                && p.PaymentType == PaymentType.InitialPayment
                && p.PaymentStatus != PaymentTransactionStatus.Paid
                && !p.IsDeleted)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();

        if (existingInitial != null)
            return existingInitial;

        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC
        var moveInYear = tenant.LeaseStartYear ?? now.Year;
        var moveInMonth = tenant.LeaseStartMonth ?? now.Month;

        // Honor a rent change scheduled to take effect on or before the tenant's actual expected
        // move-in month — pick the latest such change (closest to, but not after, move-in), not just
        // whatever the most-recently-created PendingRentChange happens to be.
        var (effectiveRentFee, effectiveDepositFee) = await _vacateOwedCalculator.PriceForMonthAsync(house, moveInMonth, moveInYear);

        var totalAmount = effectiveDepositFee + effectiveRentFee;
        // The initial payment covers the tenant's real move-in month (a pre-registered tenant may move in
        // months after this row is created) — same Month/Year/DueDate derivation as TenantService's
        // IsAwaitingExistingTenant fast-path.
        var dueDate = new DateTime(moveInYear, moveInMonth,
            Math.Min(flat.RentDueDay, DateTime.DaysInMonth(moveInYear, moveInMonth)));

        var payment = new PaymentRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            HouseId = houseId,
            FlatId = flat.Id,
            LandlordId = flat.LandlordId,
            Amount = totalAmount,
            AmountPaid = 0,
            Balance = totalAmount,
            RentAmount = effectiveRentFee,
            DepositAmount = effectiveDepositFee,
            ServiceChargeAmount = 0m,
            PaymentStatus = PaymentTransactionStatus.Pending,
            PaymentType = PaymentType.InitialPayment,
            PaymentMethod = PaymentMethod.Mpesa,
            PhoneNumber = phoneNumber,
            DueDate = dueDate,
            Month = moveInMonth,
            Year = moveInYear,
            IsInitialPayment = true,
            TenancyCycle = tenant.TenancyCycle,
            Description = "Initial payment: Deposit + Rent",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _context.Payments.AddAsync(payment);
        await _context.SaveChangesAsync();
        return payment;
    }

    // Advance/pay-ahead target row for an already-onboarded tenant: the earliest month in the current
    // tenancy cycle that isn't fully settled (existing row returned as-is, otherwise a new Rent row is
    // created). Shared by the tenant portal Pay endpoint and the staff/agent pay-on-behalf endpoint.
    // Returns (null, false) when the tenant has no house; (null, true) when, with an approved vacate, the target
    // month would fall after the vacate month — nothing is created or returned then, since the cap would refuse it.
    public async Task<(PaymentRecord? Payment, bool PastVacateMonth)> CreateAdvancePaymentRowAsync(Guid tenantId)
    {
        var tenant = await _context.Tenants
            .Include(t => t.House)
                .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == tenantId);

        if (tenant?.House == null || tenant.House.Flat == null)
            return (null, false);

        var house = tenant.House;
        var flat = house.Flat;
        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC

        // Find earliest month that has no row or still has a balance owing — skip only fully-settled months
        var cursorMonth = now.Month;
        var cursorYear = now.Year;
        for (var i = 0; i < 12; i++)
        {
            var settled = await _context.Payments.AnyAsync(p =>
                p.TenantId == tenantId && p.HouseId == house.Id
                && p.TenancyCycle == tenant.TenancyCycle
                && p.Month == cursorMonth && p.Year == cursorYear
                && !p.IsDeleted && p.Balance <= 0);

            if (!settled) break;

            cursorMonth++;
            if (cursorMonth > 12) { cursorMonth = 1; cursorYear++; }
        }

        // Every month through an approved vacate month is settled — paying ahead past it is never allowed, so
        // stop here rather than creating (and saving) a row the caller's vacate cap check would then refuse.
        // A sitting tenant's deposit pays their last N months, so paying stops at the month before them (2 Jan 2027).
        var activeVacate = await _vacateOwedCalculator.GetActiveApprovedVacateRequestAsync(tenantId);
        if (activeVacate != null)
        {
            var covered = activeVacate.SitDeposit ? Math.Max(1, activeVacate.DepositMonthsCovered) : 0;
            if (cursorYear * 12 + cursorMonth > activeVacate.VacateYear * 12 + activeVacate.VacateMonth - covered)
                return (null, true);
        }

        // If an unpaid row already exists for the target month, return it instead of creating a duplicate
        var existingForMonth = await _context.Payments.FirstOrDefaultAsync(p =>
            p.TenantId == tenantId && p.HouseId == house.Id
            && p.TenancyCycle == tenant.TenancyCycle
            && p.Month == cursorMonth && p.Year == cursorYear
            && !p.IsDeleted);

        if (existingForMonth != null)
            return (existingForMonth, false);

        // Honor any rent change effective for this specific target month (same "latest applicable" rule as
        // CreateInitialPaymentAsync) rather than always billing today's rate.
        var totalDue = (await _vacateOwedCalculator.PriceForMonthAsync(house, cursorMonth, cursorYear)).Rent;

        var rentDueDay = Math.Min(flat.RentDueDay, DateTime.DaysInMonth(cursorYear, cursorMonth));
        var newPayment = new PaymentRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            HouseId = house.Id,
            FlatId = flat.Id,
            LandlordId = flat.LandlordId,
            Amount = totalDue,
            AmountPaid = 0,
            Balance = totalDue,
            RentAmount = totalDue,
            ServiceChargeAmount = 0m,
            PaymentStatus = PaymentTransactionStatus.Pending,
            PaymentType = PaymentType.Rent,
            PhoneNumber = tenant.PhoneNumber,
            DueDate = new DateTime(cursorYear, cursorMonth, rentDueDay),
            Month = cursorMonth,
            Year = cursorYear,
            TenancyCycle = tenant.TenancyCycle,
            IsInitialPayment = false,
            Description = $"Monthly rent - {new DateTime(cursorYear, cursorMonth, 1):MMMM yyyy}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _context.Payments.AddAsync(newPayment);
        await _context.SaveChangesAsync();
        return (newPayment, false);
    }

    public async Task<STKPushResponse> InitiatePaymentAsync(Guid paymentId, string phoneNumber, decimal? overrideAmount = null, Guid? initiatedByUserId = null)
    {
        var payment = await _context.Payments
            .Include(p => p.House)
            .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(p => p.Id == paymentId)
            ?? throw new Exception("Payment not found");

        var house = payment.House!;
        var flat = house.Flat!;

        payment.PhoneNumber = phoneNumber;
        // A typed amount already had its charge set by the caller from the amount prompted; otherwise key it on
        // what the row owes.
        if (!overrideAmount.HasValue) await EnsureServiceChargeAsync(payment);

        // Every caller that sets RequestedDistributionAmount also passes the matching override; a push
        // without one charges the row's own balance, so any lump-sum/advance intent left by an earlier
        // (e.g. timed-out) attempt must not be applied to it.
        if (!overrideAmount.HasValue)
            payment.RequestedDistributionAmount = null;

        var reference = $"PAY-{paymentId.ToString().Substring(0, 8).ToUpper()}";
        var description = payment.IsInitialPayment
            ? $"Deposit+Rent {flat.FlatName}"
            : $"Rent {house.HouseNumber}";

        var chargeAmount = overrideAmount ?? ((payment.Balance > 0 ? payment.Balance : payment.Amount) + (payment.ServiceChargeAmount ?? 0m));
        // Every route that sends an M-Pesa prompt (tenant self-pay, staff pay-on-behalf, retry) passes through here.
        await EnforcePaymentLimitsAsync(payment.TenantId, chargeAmount);

        var stkResponse = await _mpesaService.InitiateSTKPushAsync(new STKPushRequest
        {
            PhoneNumber = phoneNumber,
            Amount = chargeAmount,
            AccountReference = reference,
            TransactionDesc = description,
            TenantId = payment.TenantId.ToString(),
            HouseId = payment.HouseId.ToString(),
            PaymentId = paymentId.ToString()
        });

        payment.CheckoutRequestId = stkResponse.CheckoutRequestID;
        payment.MerchantRequestId = stkResponse.MerchantRequestID;
        payment.UpdatedAt = DateTime.UtcNow;

        _context.PaymentCheckoutAttempts.Add(new PaymentCheckoutAttempt
        {
            PaymentId = payment.Id,
            CheckoutRequestId = stkResponse.CheckoutRequestID,
            AttemptStatus = "Processing",
            ServiceChargeAmount = payment.ServiceChargeAmount,
            RequestedAmount = chargeAmount,
            InitiatedByUserId = initiatedByUserId
        });

        await _context.SaveChangesAsync();

        return stkResponse;
    }

    /// <summary>Admin-set limits (Company settings > Operations). Empty = no limit. Throws with a user-safe message.</summary>
    private async Task EnforcePaymentLimitsAsync(Guid tenantId, decimal chargeAmount)
    {
        var limits = await _context.CompanySettings.AsNoTracking()
            .Select(c => new { c.MaxSinglePaymentAmount, c.MaxDailyPaymentPerTenant }).FirstOrDefaultAsync();
        if (limits == null) return;

        if (limits.MaxSinglePaymentAmount is > 0 && chargeAmount > limits.MaxSinglePaymentAmount)
            throw new InvalidOperationException(
                $"A single payment cannot be more than KES {limits.MaxSinglePaymentAmount:N0}. Please pay in smaller amounts.");

        if (limits.MaxDailyPaymentPerTenant is > 0)
        {
            var dayStartUtc = DateTime.UtcNow.AddHours(3).Date.AddHours(-3); // Kenya (EAT) day
            var paidToday = await _context.Payments
                .Where(p => p.TenantId == tenantId && !p.IsDeleted && p.PaidAt >= dayStartUtc)
                .SumAsync(p => (decimal?)p.AmountPaid) ?? 0m;
            if (paidToday + chargeAmount > limits.MaxDailyPaymentPerTenant)
                throw new InvalidOperationException(
                    "This would go over the daily payment limit for this account. Please try again tomorrow or contact management.");
        }
    }

    /// <summary>
    /// F5: a success callback naming a different phone from the one we prompted is recorded as a security event. The payment
    /// is still settled as usual (from the amount we stored), so this only warns. Vacate prompts do not keep the phone. Never throws.
    /// </summary>
    private async Task CheckCallbackPhoneAsync(string cid, PaymentCheckoutAttempt? rentAttempt, string? callbackPhone)
    {
        try
        {
            string? prompted = null;
            if (rentAttempt != null)
                prompted = await _context.Payments.IgnoreQueryFilters().Where(p => p.Id == rentAttempt.PaymentId).Select(p => p.PhoneNumber).FirstOrDefaultAsync();
            else
                prompted = await _context.ComplaintCheckoutAttempts.Where(a => a.CheckoutRequestId == cid).Select(a => a.PhoneNumber).FirstOrDefaultAsync();

            if (CallbackPhoneCheck.Matches(prompted, callbackPhone) != false) return;
            _logger.LogWarning("Callback for {CheckoutRequestId} names {CallbackPhone}, but the prompt went to {Prompted}",
                cid, CallbackPhoneCheck.Mask(callbackPhone), CallbackPhoneCheck.Mask(prompted));
            await _securityEvents.RecordAsync("Payments", "CallbackPhoneMismatch", "Warning",
                $"An M-Pesa success callback for prompt {cid} names {CallbackPhoneCheck.Mask(callbackPhone)}, but the prompt was sent to {CallbackPhoneCheck.Mask(prompted)}. The payment was settled from the amount we prompted; check it against the M-Pesa statement.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Phone check for {CheckoutRequestId} failed", cid);
        }
    }

    /// <summary>The prompt this call claimed (F4), so the claim can be released if applying it fails.</summary>
    private sealed class CallbackClaim
    {
        public string? Table;
        public string? CheckoutRequestId;
        public DateTime Stamp;
    }

    /// <summary>
    /// Applies a callback. Each prompt is claimed in the database first (one conditional UPDATE on ProcessedAt), so two
    /// callers applying the same prompt at the same moment (the live callback, the automatic check, reconciliation) can never
    /// both apply it. If applying fails, the claim is released so the prompt can still be settled.
    /// </summary>
    public async Task ProcessCallbackAsync(MpesaCallback callback)
    {
        var claim = new CallbackClaim();
        try
        {
            await ProcessCallbackCoreAsync(callback, claim);
        }
        catch
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    /// <summary>Claims the prompt for this call. False means another caller already claimed (or processed) it.</summary>
    private async Task<bool> TryClaimAsync(CallbackClaim claim, string table, string cid)
    {
        var stamp = DateTime.UtcNow;
        var n = table switch
        {
            "rent" => await _context.PaymentCheckoutAttempts.IgnoreQueryFilters()
                .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)stamp)),
            "complaint" => await _context.ComplaintCheckoutAttempts
                .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)stamp)),
            _ => await _context.VacateCheckoutAttempts
                .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)stamp))
        };
        if (n == 0) return false;
        claim.Table = table; claim.CheckoutRequestId = cid; claim.Stamp = stamp;
        return true;
    }

    /// <summary>Undoes this call's claim when nothing was applied, so the prompt is not left looking processed. Never throws.</summary>
    private async Task ReleaseClaimAsync(CallbackClaim claim)
    {
        if (claim.CheckoutRequestId == null) return;
        var cid = claim.CheckoutRequestId; var stamp = claim.Stamp;
        try
        {
            _context.ChangeTracker.Clear();
            _ = claim.Table switch
            {
                "rent" => await _context.PaymentCheckoutAttempts.IgnoreQueryFilters()
                    .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == stamp)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)null)),
                "complaint" => await _context.ComplaintCheckoutAttempts
                    .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == stamp)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)null)),
                _ => await _context.VacateCheckoutAttempts
                    .Where(a => a.CheckoutRequestId == cid && a.ProcessedAt == stamp)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessedAt, (DateTime?)null))
            };
            claim.CheckoutRequestId = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release the claim on prompt {CheckoutRequestId}; reconciliation will flag it", cid);
        }
    }

    private async Task ProcessCallbackCoreAsync(MpesaCallback callback, CallbackClaim claim)
    {
        var details = _mpesaService.ExtractPaymentDetails(callback);
        var checkoutRequestId = callback.Body.stkCallback.CheckoutRequestID;

        _logger.LogInformation("Processing M-Pesa callback for {CheckoutRequestId}, ResultCode: {ResultCode}",
            checkoutRequestId, details.ResultCode);

        var checkoutAttempt = await _context.PaymentCheckoutAttempts
            .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

        // ProcessedAt is stamped ONLY when a real M-Pesa callback for this attempt has been processed
        // (timeout paths mark AttemptStatus "Failed" but leave it null), so it's the genuine-duplicate signal.
        if (checkoutAttempt != null && checkoutAttempt.ProcessedAt != null)
        {
            // A payment recorded before its callback arrived (automatically, receipt to follow) only gets its receipt here.
            if (details.IsSuccess && await ConfirmedPaymentRecorder.AttachLateReceiptAsync(_context, checkoutRequestId, details.MpesaReceiptNumber))
            {
                _logger.LogInformation("Receipt {Receipt} attached to already-recorded prompt {CheckoutRequestId}", details.MpesaReceiptNumber, checkoutRequestId);
                return;
            }
            _logger.LogWarning("Duplicate callback received for already-processed CheckoutRequestId: {CheckoutRequestId} — ignoring.", checkoutRequestId);
            return;
        }

        // Claim the rent prompt before touching any money: a second caller arriving at the same moment stops here.
        if (checkoutAttempt != null)
        {
            if (!await TryClaimAsync(claim, "rent", checkoutRequestId))
            {
                _logger.LogWarning("Prompt {CheckoutRequestId} is already being applied by another caller — ignoring this one.", checkoutRequestId);
                return;
            }
            checkoutAttempt.ProcessedAt = claim.Stamp; // keep the tracked copy in step with the database
        }

        // A callback the app built itself after M-Pesa confirmed the payment (Reconciliation or the automatic check)
        // is expected to arrive after a timeout: it must not raise "possible duplicate" warnings.
        var recordedByUs = ConfirmedPaymentRecorder.IsRecordedByUs(details.ResultDescription);
        if (details.IsSuccess && !recordedByUs)
            await CheckCallbackPhoneAsync(checkoutRequestId, checkoutAttempt, details.PhoneNumber);
        var receiptText = string.IsNullOrWhiteSpace(details.MpesaReceiptNumber) ? "to follow" : details.MpesaReceiptNumber;

        // A non-Processing status with no ProcessedAt means a timeout (scheduler sweep or client give-up)
        // already told the user this attempt failed, without M-Pesa ever having answered.
        // A prompt held because M-Pesa's check could not answer was not timed out: no late-success warning for it.
        var wasTimeoutMarked = checkoutAttempt != null
            && checkoutAttempt.ResultDesc != CallbackLogMarks.Held
            && (checkoutAttempt.AttemptStatus == "Failed" || checkoutAttempt.AttemptStatus == "Cancelled"
                || checkoutAttempt.AttemptStatus == AttemptStatuses.Unconfirmed || checkoutAttempt.AttemptStatus == AttemptStatuses.PaidAtMpesa);

        // ── Complaint Charge Branch (tenant-billed complaint paid by tenant or on their behalf) ──
        if (checkoutAttempt == null)
        {
            var complaintAttempt = await _context.ComplaintCheckoutAttempts
                .Include(a => a.Complaint)
                .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

            if (complaintAttempt != null)
            {
                if (complaintAttempt.ProcessedAt != null)
                {
                    if (details.IsSuccess && await ConfirmedPaymentRecorder.AttachLateReceiptAsync(_context, checkoutRequestId, details.MpesaReceiptNumber))
                        return;
                    _logger.LogWarning("Duplicate callback for already-processed complaint CheckoutRequestId: {CheckoutRequestId} — ignoring.", checkoutRequestId);
                    return;
                }

                var cmp = complaintAttempt.Complaint!;
                if (!await TryClaimAsync(claim, "complaint", checkoutRequestId))
                {
                    _logger.LogWarning("Complaint prompt {CheckoutRequestId} is already being applied by another caller — ignoring this one.", checkoutRequestId);
                    return;
                }
                complaintAttempt.ProcessedAt = claim.Stamp;
                complaintAttempt.ResultCode = details.ResultCode.ToString();
                complaintAttempt.ResultDesc = details.ResultDescription;

                if (details.IsSuccess)
                {
                    complaintAttempt.AttemptStatus = "Success";
                    complaintAttempt.MpesaReceiptNumber = details.MpesaReceiptNumber;

                    if (cmp.TenantChargePaidAt != null)
                    {
                        await _context.SaveChangesAsync();
                        _logger.LogWarning("Late SUCCESS for already-paid complaint {Ticket} (CheckoutRequestId {Id}) — possible duplicate charge, not re-applied.", cmp.TicketNumber, checkoutRequestId);
                        try
                        {
                            await _notificationService.SendToRolesAsync(
                                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Manager, NotificationAudience.Accountant },
                                $"Possible duplicate M-Pesa charge on complaint {cmp.TicketNumber} — it was already paid. Please verify and reconcile manually. Receipt: {details.MpesaReceiptNumber}",
                                "payment", "Complaint", cmp.Id.ToString());
                        }
                        catch (Exception ex) { _logger.LogError(ex, "Failed to send complaint duplicate-charge notification"); }
                        return;
                    }

                    cmp.TenantChargePaidAt = DateTime.UtcNow;
                    cmp.TenantChargeReceipt = details.MpesaReceiptNumber;
                    cmp.TenantChargePaidBy = complaintAttempt.PaidBy;
                    cmp.TenantChargePaidByAdminId = complaintAttempt.InitiatedByAdminId;
                    _context.ComplaintStatusHistory.Add(new ComplaintStatusHistoryEntry
                    {
                        Id = Guid.NewGuid(),
                        ComplaintId = cmp.Id,
                        FromStatus = cmp.Status,
                        ToStatus = cmp.Status,
                        ChangedByTenantId = complaintAttempt.PaidBy == "Tenant" ? (Guid?)cmp.TenantId : null,
                        ChangedByAdminId = complaintAttempt.PaidBy == "Management" ? complaintAttempt.InitiatedByAdminId : (Guid?)null,
                        Notes = $"Complaint charge of KES {complaintAttempt.Amount:N2} paid ({(complaintAttempt.PaidBy == "Tenant" ? "by tenant" : "by management on tenant's behalf")}). Receipt {receiptText}",
                        ChangedAt = DateTime.UtcNow
                    });
                    await _context.SaveChangesAsync();

                    await NotifyOutcomeAsync(cmp.TenantId, complaintAttempt.PaidBy == "Management" ? complaintAttempt.InitiatedByAdminId : null,
                        AttemptStatuses.Success, "0", complaintAttempt.CreatedAt, details.MpesaReceiptNumber, complaintAttempt.Amount,
                        $"Complaint {cmp.TicketNumber}", "Complaint", cmp.Id);
                    try
                    {
                        await _notificationService.SendToRolesAsync(
                            new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager, NotificationAudience.Accountant },
                            $"Complaint {cmp.TicketNumber} charge of KES {complaintAttempt.Amount:N2} has been paid — it can now be escalated to the agent.",
                            "property", "Complaint", cmp.Id.ToString());
                    }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of complaint charge payment"); }
                }
                else
                {
                    var mappedDesc = details.ResultCode switch
                    {
                        1 or 1001 => "Insufficient M-Pesa balance",
                        1002      => "M-Pesa transaction limit exceeded",
                        1032      => "Payment cancelled on the phone",
                        2001      => "Wrong M-Pesa PIN entered",
                        1037      => "Payment timed out — phone not reached",
                        _         => !string.IsNullOrWhiteSpace(details.ResultDescription) ? details.ResultDescription : "Payment failed"
                    };
                    complaintAttempt.AttemptStatus = "Failed";
                    complaintAttempt.ResultDesc = mappedDesc;
                    complaintAttempt.RetryCount++;
                    await _context.SaveChangesAsync();

                    // Tenant and, when management paid on their behalf, the staff member are both told what M-Pesa said.
                    await NotifyOutcomeAsync(cmp.TenantId, complaintAttempt.PaidBy == "Management" ? complaintAttempt.InitiatedByAdminId : null,
                        AttemptStatuses.Failed, details.ResultCode.ToString(), complaintAttempt.CreatedAt, null, null,
                        $"Complaint {cmp.TicketNumber}", "Complaint", cmp.Id);
                }
                return;
            }
        }

        // ── Vacate Settlement Branch ─────────────────────────────────────────────
        if (checkoutAttempt == null)
        {
            var vacateAttempt = await _context.VacateCheckoutAttempts
                .Include(a => a.VacateSettlement)
                .FirstOrDefaultAsync(a => a.CheckoutRequestId == checkoutRequestId);

            if (vacateAttempt != null)
            {
                // Same rule as the main payment flow: ProcessedAt is stamped only by a real callback, so it's
                // the genuine-duplicate signal; Failed/Cancelled without it means a timeout already fired.
                if (vacateAttempt.ProcessedAt != null)
                {
                    if (details.IsSuccess && await ConfirmedPaymentRecorder.AttachLateReceiptAsync(_context, checkoutRequestId, details.MpesaReceiptNumber))
                        return;
                    _logger.LogWarning("Duplicate callback received for already-processed vacate CheckoutRequestId: {CheckoutRequestId} — ignoring.", checkoutRequestId);
                    return;
                }

                var vacateWasTimeoutMarked = vacateAttempt.AttemptStatus == "Failed" || vacateAttempt.AttemptStatus == "Cancelled";

                if (!await TryClaimAsync(claim, "vacate", checkoutRequestId))
                {
                    _logger.LogWarning("Vacate prompt {CheckoutRequestId} is already being applied by another caller — ignoring this one.", checkoutRequestId);
                    return;
                }
                vacateAttempt.ProcessedAt = claim.Stamp;
                vacateAttempt.ResultCode = details.ResultCode.ToString();
                vacateAttempt.ResultDesc = details.ResultDescription;

                var settlement = vacateAttempt.VacateSettlement!;

                // The settlement was voided (cancelled, or replaced on re-approval) while this push was
                // outstanding — the money belongs to no live settlement, so don't apply it or set PaidAt;
                // flag it for manual reconciliation instead.
                if (details.IsSuccess && settlement.IsVoided)
                {
                    vacateAttempt.AttemptStatus = "Success";
                    await _context.SaveChangesAsync();

                    _logger.LogWarning(
                        "SUCCESS callback for vacate CheckoutRequestId {CheckoutRequestId} on voided VacateSettlement {SettlementId} (VacateRequest {VacateRequestId}), KES {Amount} — not applied, flagging for manual reconciliation.",
                        checkoutRequestId, settlement.Id, settlement.VacateRequestId, details.Amount);

                    var voidedHouse = await _context.Houses.FirstOrDefaultAsync(h => h.Id == settlement.HouseId);
                    try
                    {
                        await _notificationService.SendToRolesAsync(
                            new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin,
                                    NotificationAudience.Manager, NotificationAudience.Accountant },
                            $"An M-Pesa payment of KES {details.Amount:N2} for house {voidedHouse?.HouseNumber} arrived for a vacate settlement that has since been voided — it was NOT applied. Please verify with the tenant and reconcile manually. Settlement: {settlement.Id}, VacateRequest: {settlement.VacateRequestId}, Receipt: {details.MpesaReceiptNumber}, CheckoutRequestId: {checkoutRequestId}",
                            "payment");
                    }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate voided-settlement reconciliation notification"); }
                    return;
                }

                // Vacate equivalent of the superseded-attempt case: a settlement allows several attempts, so a
                // late success after another attempt already paid it is a likely duplicate M-Pesa charge —
                // don't re-apply it, flag it for manual reconciliation instead.
                if (details.IsSuccess && settlement.PaidAt != null)
                {
                    vacateAttempt.AttemptStatus = "Success";
                    await _context.SaveChangesAsync();

                    _logger.LogWarning(
                        "Late SUCCESS callback for vacate CheckoutRequestId {CheckoutRequestId} on already-paid VacateSettlement {SettlementId} — possible duplicate charge, not re-applied.",
                        checkoutRequestId, settlement.Id);

                    var dupHouse = await _context.Houses.FirstOrDefaultAsync(h => h.Id == settlement.HouseId);
                    try
                    {
                        await _notificationService.SendToRolesAsync(
                            new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin,
                                    NotificationAudience.Manager, NotificationAudience.Accountant },
                            $"Possible duplicate M-Pesa charge on the vacate settlement for house {dupHouse?.HouseNumber} — a successful payment callback arrived for a settlement that was already paid. Please verify with the tenant and reconcile manually. Receipt: {details.MpesaReceiptNumber}, CheckoutRequestId: {checkoutRequestId}",
                            "payment");
                    }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate duplicate-charge reconciliation notification"); }
                    return;
                }

                if (details.IsSuccess)
                {
                    vacateAttempt.AttemptStatus = "Success";
                    vacateAttempt.MpesaReceiptNumber = details.MpesaReceiptNumber;   // printed on the settlement receipt
                    settlement.PaidAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();

                    var vacateTenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == settlement.TenantId);
                    var vacateHouse = await _context.Houses.FirstOrDefaultAsync(h => h.Id == settlement.HouseId);
                    var vacateHouseNumber = vacateHouse?.HouseNumber ?? "";

                    if (vacateWasTimeoutMarked && !recordedByUs)
                    {
                        _logger.LogWarning(
                            "SUCCESS callback for vacate CheckoutRequestId {CheckoutRequestId} arrived after the attempt was already marked timed out — settlement marked paid, flagging for review.",
                            checkoutRequestId);

                        try
                        {
                            await _notificationService.SendToRolesAsync(
                                new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin,
                                        NotificationAudience.Manager, NotificationAudience.Accountant },
                                $"A vacate settlement payment of KES {details.Amount:N2} for house {vacateHouseNumber} succeeded after the system had already marked it as timed out. The settlement has been marked paid — please verify no duplicate charge or retry confusion occurred. Receipt: {details.MpesaReceiptNumber}, CheckoutRequestId: {checkoutRequestId}",
                                "payment");
                        }
                        catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate late-success-after-timeout notification"); }
                    }

                    if (vacateTenant != null)
                    {
                        await NotifyOutcomeAsync(settlement.TenantId, vacateAttempt.InitiatedByUserId, AttemptStatuses.Success, "0",
                            vacateAttempt.CreatedAt, details.MpesaReceiptNumber, settlement.Amount, $"House {vacateHouseNumber} vacate settlement", null, null);

                        try { await _emailService.SendVacateSettlementPaidTenantEmailAsync(vacateTenant.Email, vacateTenant.FirstName, vacateHouseNumber, vacateTenant.Id.ToString(), true); }
                        catch (Exception ex) { _logger.LogError(ex, "Failed to send vacate settlement paid email to tenant"); }
                    }

                    try
                    {
                        await _notificationService.SendToRolesAsync(
                            new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Secretary, NotificationAudience.Manager },
                            $"Vacate settlement payment received for house {vacateHouseNumber}.",
                            "property");
                    }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to notify management of vacate settlement payment"); }
                }
                else
                {
                    var mappedDesc = details.ResultCode switch
                    {
                        1 or 1001 => "Insufficient M-Pesa balance",
                        1002      => "M-Pesa transaction limit exceeded",
                        2001      => "Wrong M-Pesa PIN entered",
                        1037      => "Payment timed out — phone not reached",
                        _         => !string.IsNullOrWhiteSpace(details.ResultDescription)
                                         ? details.ResultDescription
                                         : "Payment failed"
                    };
                    vacateAttempt.AttemptStatus = "Failed";
                    vacateAttempt.ResultDesc = mappedDesc;
                    vacateAttempt.RetryCount++;
                    await _context.SaveChangesAsync();

                    // No "please try again" for a voided settlement — the pay endpoint can't find it, so a retry
                    // is guaranteed to fail.
                    var vacateTenant = settlement.IsVoided
                        ? null
                        : await _context.Tenants.FirstOrDefaultAsync(t => t.Id == settlement.TenantId);
                    if (vacateTenant != null)
                    {
                        await NotifyOutcomeAsync(settlement.TenantId, vacateAttempt.InitiatedByUserId, AttemptStatuses.Failed, details.ResultCode.ToString(),
                            vacateAttempt.CreatedAt, null, null, "Vacate settlement", null, null);
                    }
                }

                return;
            }
        }

        var payment = checkoutAttempt != null
            ? await _context.Payments
                .Include(p => p.Tenant)
                .Include(p => p.House)
                .ThenInclude(h => h!.Flat)
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(p => p.Id == checkoutAttempt.PaymentId)
            : await _context.Payments
                .Include(p => p.Tenant)
                .Include(p => p.House)
                .ThenInclude(h => h!.Flat)
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(p => p.CheckoutRequestId == checkoutRequestId);

        if (payment == null)
        {
            _logger.LogWarning("Payment not found for CheckoutRequestId: {CheckoutRequestId}", checkoutRequestId);
            await ReleaseClaimAsync(claim); // nothing was applied
            return;
        }

        var isSupersededAttempt = payment.CheckoutRequestId != checkoutRequestId;
        if (isSupersededAttempt && details.IsSuccess)
        {
            _logger.LogWarning(
                "Late SUCCESS callback for superseded CheckoutRequestId {CheckoutRequestId} on Payment {PaymentId} — payment already completed via a newer attempt. Tenant may have been charged twice on M-Pesa. Flagging for manual reconciliation, no money applied.",
                checkoutRequestId, payment.Id);

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Accountant },
                    $"Possible duplicate M-Pesa charge detected for {payment.Tenant?.FirstName} {payment.Tenant?.LastName} (House {payment.House?.HouseNumber}) — a late successful payment callback arrived for an already-completed payment. Please verify with the tenant and reconcile manually. CheckoutRequestId: {checkoutRequestId}",
                    "payment");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send duplicate-charge reconciliation notification");
            }

            if (checkoutAttempt != null)
            {
                checkoutAttempt.ProcessedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }

            // The tenant paid twice for the same bill. Tell them now, in app, push and email, so they do not pay a third time.
            try
            {
                var dupNet = details.Amount.HasValue ? details.Amount.Value - (checkoutAttempt?.ServiceChargeAmount ?? 0m) : 0m;
                var dupMoney = dupNet > 0 ? $"KES {dupNet:N2} " : string.Empty;
                var dupReceipt = string.IsNullOrWhiteSpace(details.MpesaReceiptNumber) ? string.Empty : $" Receipt {details.MpesaReceiptNumber}.";
                var dupName = $"{payment.Tenant?.FirstName} {payment.Tenant?.LastName}".Trim();
                var dupLabel = $"House {payment.House?.HouseNumber}";
                var dupNotice = new PaymentNotice(
                    $"Second payment received - {dupLabel}",
                    $"A second payment of {dupMoney}reached us for a bill that was already paid ({dupLabel}).{dupReceipt} Our team is checking it and will contact you. Please do not pay again.",
                    $"A second payment of {dupMoney}arrived for {dupName}'s bill that was already paid ({dupLabel}).{dupReceipt} The accountants have been alerted. Do not send another prompt.");
                await new PaymentOutcomeNotifier(_context, _notificationService, _emailService, _logger)
                    .NotifyAsync(payment.TenantId, checkoutAttempt?.InitiatedByUserId, dupNotice, "Payment", payment.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to tell the tenant about the duplicate charge");
            }
            return;
        }

        string? failedStatusToTell = null;
        string? failedCodeToTell = null;

        if (details.IsSuccess && details.Amount.HasValue)
        {
            payment.MpesaResultCode = details.ResultCode.ToString();
            payment.MpesaResultDesc = details.ResultDescription;
            payment.UpdatedAt = DateTime.UtcNow;

            List<(int month, int year, decimal applied)>? itemizedBreakdown = null;
            // The amount paid is what WE asked for in this prompt (stored on the attempt), never more than the callback says.
            // The callback's own figure is not trusted on its own: M-Pesa's status check confirms paid or not, never the amount.
            var priorAmountPaid = payment.AmountPaid;
            var amounts = RentCallbackAmounts.Compute(checkoutAttempt?.RequestedAmount, details.Amount.Value,
                payment.ServiceChargeAmount ?? 0m, payment.Amount, priorAmountPaid, payment.RequestedDistributionAmount);
            var netCollected = amounts.NetCollected;
            var appliedToThisRow = amounts.AppliedToRow;
            if (amounts.Mismatch)
            {
                _logger.LogWarning(
                    "Callback amount {CallbackAmount} for {CheckoutRequestId} differs from the amount prompted {Requested}; applied the smaller ({Paid})",
                    details.Amount.Value, checkoutRequestId, checkoutAttempt?.RequestedAmount, amounts.Paid);
                try
                {
                    await _notificationService.SendToRolesAsync(
                        new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Accountant },
                        $"An M-Pesa callback for {payment.Tenant?.FirstName} {payment.Tenant?.LastName} (House {payment.House?.HouseNumber}) said KES {details.Amount.Value:N2}, but the prompt was for KES {checkoutAttempt?.RequestedAmount:N2}. Only KES {amounts.Paid:N2} was applied. Please check the M-Pesa statement. Receipt: {details.MpesaReceiptNumber}, CheckoutRequestId: {checkoutRequestId}",
                        "payment");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send the callback amount mismatch alert");
                }
            }

            // Captured before payment.Balance is mutated below, so the reward formula later in this
            // method mirrors InitiatePaymentAsync's (Balance-or-Amount) exactly — the amount actually
            // requested in the STK push for THIS transaction, not the balance left after applying it.
            var rentDueBeforeThisTransaction = payment.Balance > 0 ? payment.Balance : payment.Amount;

            payment.AmountPaid = priorAmountPaid + appliedToThisRow;
            payment.Balance = Math.Max(0, payment.Amount - payment.AmountPaid);
            payment.MpesaReceiptNumber = details.MpesaReceiptNumber;
            payment.PaidAt = DateTime.UtcNow;
            // Single source of truth for PaymentMethod: this is the one place that confirms a
            // genuine M-Pesa transaction happened, so it's the one place that stamps it — covers
            // every creation path (CreateInitialPaymentAsync, GenerateMonthlyPaymentsAsync,
            // PaymentDistributionService, the TenantService/VacateController backfill sites) without
            // needing to touch each one individually.
            payment.PaymentMethod = PaymentMethod.Mpesa;

            if (appliedToThisRow > 0)
            {
                _context.PaymentApplications.Add(new PaymentApplication
                {
                    PaymentId = payment.Id,
                    MpesaReceiptNumber = details.MpesaReceiptNumber ?? string.Empty,
                    AmountApplied = appliedToThisRow,
                    CheckoutRequestId = checkoutRequestId,
                    AppliedAt = DateTime.UtcNow
                });
            }

            if (payment.Balance <= 0)
            {
                payment.PaymentStatus = PaymentTransactionStatus.Paid;
                var house = payment.House!;
                // An outgoing (SettlingVacate) tenant's late payment must not touch the released house.
                if (!await _context.Tenants.AnyAsync(t => t.Id == payment.TenantId && t.TenantStatus == TenantStatus.SettlingVacate))
                {
                    // The deposit row moves the tenant in (Paid, Occupied) as before; a rent row sets the status from the
                    // months due so far, and a month paid ahead leaves it alone.
                    if (payment.IsInitialPayment) house.PaymentStatus = PaymentStatus.Paid;
                    else if (await HouseStatusAfterAsync(payment) is { } s) house.PaymentStatus = s;
                    house.OccupancyStatus = OccupancyStatus.Occupied;
                    house.UpdatedAt = DateTime.UtcNow;
                }

                if (payment.IsInitialPayment)
                {
                    var tenant = await _context.PortalUsers
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(u => u.Id == payment.TenantId) as Tenant;

                    if (tenant != null)
                    {
                        tenant.HasCompletedInitialPayment = true;
                        tenant.TenantStatus = TenantStatus.Pending;

                        if (tenant.HouseId.HasValue)
                        {
                            try
                            {
                                var historyHouse = await _context.Houses
                                    .Include(h => h.Flat)
                                    .FirstOrDefaultAsync(h => h.Id == tenant.HouseId.Value);
                                if (historyHouse != null)
                                {
                                    await _context.TenantHouseHistories.AddAsync(new TenantHouseHistory
                                    {
                                        Id = Guid.NewGuid(),
                                        HouseId = historyHouse.Id,
                                        TenantId = tenant.Id,
                                        TenantFirstName = tenant.FirstName,
                                        TenantLastName = tenant.LastName,
                                        TenantEmail = tenant.Email,
                                        TenantPhone = tenant.PhoneNumber,
                                        HouseNumber = historyHouse.HouseNumber,
                                        FlatName = historyHouse.Flat?.FlatName ?? "",
                                        AssignedAt = DateTime.UtcNow,
                                        RemovedAt = null,
                                        TenancyCycle = tenant.TenancyCycle
                                    });
                                }
                            }
                            catch (Exception ex) { _logger.LogError(ex, "Failed to write TenantHouseHistory for tenant {TenantId}", tenant.Id); }
                        }

                        // TemporaryInitialPassword is intentionally NOT cleared here — it stays intact until
                        // the tenant actually verifies (see PortalAuthService.VerifyEmailAsync), so a resend
                        // remains possible indefinitely if this send fails or the tenant never clicks the link.
                        string? verificationLink = null;
                        var tempPassword = tenant.TemporaryInitialPassword;
                        if (!string.IsNullOrEmpty(tenant.EmailVerificationToken) &&
                            !string.IsNullOrEmpty(tempPassword))
                        {
                            verificationLink = _frontendUrlService.GetPortalEmailVerificationUrl(
                                tenant.EmailVerificationToken, tenant.Email, PortalUserType.Tenant);
                        }

                        // First successful payment → combined account-ready email (login details +
                        // agreement-signing instructions), replacing the previous separate
                        // SendPortalVerifyWithPasswordEmailAsync + SendAgreementForSigningAsync pair.
                        var emailSent = false;
                        for (var attempt = 1; attempt <= 3 && !emailSent; attempt++)
                        {
                            try
                            {
                                await _emailService.SendAccountReadyEmailAsync(
                                    tenant.Email, tenant.FirstName, verificationLink, tempPassword, tenant.Id.ToString(), true);
                                emailSent = true;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Failed to send account-ready email to tenant {Email} (attempt {Attempt}/3)", ShmsBackend.Api.Common.LogMask.Email(tenant.Email), attempt);
                                if (attempt < 3) await Task.Delay(2000);
                            }
                        }

                        if (emailSent && verificationLink != null)
                        {
                            tenant.VerificationEmailSentAt = DateTime.UtcNow;
                        }
                        await _context.SaveChangesAsync();
                    }

                    // This tenant's initial payment just completed — any other explorer's Pending
                    // interest in this same house is now stale; the house is genuinely taken.
                    var supersededInterests = await _context.ExplorerInterests
                        .Where(ei => ei.HouseId == payment.HouseId && ei.Status == "Pending")
                        .ToListAsync();

                    if (supersededInterests.Count > 0)
                    {
                        foreach (var interest in supersededInterests)
                            interest.Status = "Superseded";
                        await _context.SaveChangesAsync();

                        foreach (var interest in supersededInterests)
                        {
                            try
                            {
                                await _notificationService.SendForcedToUserAsync(
                                    interest.ExplorerId.ToString(),
                                    "This house has been taken — check out other available listings.",
                                    "property", "ExplorerInterest", interest.Id.ToString());
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Failed to notify explorer {ExplorerId} of superseded interest {InterestId}", interest.ExplorerId, interest.Id);
                            }
                        }
                    }
                }

                // Only money actually received in THIS transaction beyond this row goes to other months.
                var overpayment = amounts.Overpayment;
                if (overpayment > 0)
                {
                    itemizedBreakdown = await _distributionService.DistributePaymentAsync(payment.TenantId, payment.HouseId,
                        overpayment, payment.TenancyCycle, details.MpesaReceiptNumber, checkoutRequestId, payment.Id);
                }
            }
            else
            {
                payment.PaymentStatus = RowStatus.After(payment);   // an overdue month part-paid stays overdue
                var house = payment.House!;
                if (!await _context.Tenants.AnyAsync(t => t.Id == payment.TenantId && t.TenantStatus == TenantStatus.SettlingVacate))
                {
                    if (payment.IsInitialPayment) house.PaymentStatus = PaymentStatus.PartiallyPaid;
                    else if (await HouseStatusAfterAsync(payment) is { } s) house.PaymentStatus = s;
                    house.UpdatedAt = DateTime.UtcNow;
                }
            }

            if (checkoutAttempt != null)
                checkoutAttempt.AttemptStatus = "Success";

            (decimal Points, decimal NewBalance)? rewardResult = null;
            try
            {
                // Points are earned only on the rewardable (non-service-charge) portion of what was
                // actually received this transaction. payment.Amount never includes ServiceChargeAmount —
                // the real STK push total is (Balance-or-Amount) + ServiceChargeAmount (see InitiatePaymentAsync),
                // so the rewardable ratio must be rentDue's share of THAT total, not of Amount alone.
                // When this transaction funds multiple future months via the pay-ahead flow,
                // RequestedDistributionAmount holds the TRUE total pure-rent being funded (one service
                // charge applies to the whole transaction, not one per month) — use that as the rewardable
                // base instead of just the triggering row's own rent, or the ratio understates how much of
                // a multi-month payment was actually rent.
                var serviceCharge = payment.ServiceChargeAmount ?? 0m;
                var pureRentTotal = payment.RequestedDistributionAmount ?? rentDueBeforeThisTransaction;
                var totalRequested = pureRentTotal + serviceCharge;
                var rewardableRatio = totalRequested > 0 ? pureRentTotal / totalRequested : 0m;
                var rewardableAmount = amounts.Paid * rewardableRatio;

                rewardResult = await _rewardService.EarnPointsAsync(payment.TenantId, payment.HouseId, rewardableAmount, payment.IsInitialPayment, payment.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to earn reward points for payment {PaymentId}", payment.Id);
            }

            // Fully consumed by the distribution and reward math above — clear it so a later, unrelated
            // transaction on this row (e.g. a no-override retry) can't distribute or reward against it.
            payment.RequestedDistributionAmount = null;

            if (wasTimeoutMarked && !recordedByUs)
            {
                _logger.LogWarning(
                    "SUCCESS callback for CheckoutRequestId {CheckoutRequestId} on Payment {PaymentId} arrived after the attempt was already marked timed out — payment applied, flagging for review.",
                    checkoutRequestId, payment.Id);

                try
                {
                    await _notificationService.SendToRolesAsync(
                        new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin,
                                NotificationAudience.Manager, NotificationAudience.Accountant },
                        $"A payment of KES {amounts.Paid:N2} for {payment.Tenant?.FirstName} {payment.Tenant?.LastName} (House {payment.House?.HouseNumber}) succeeded after the system had already marked it as timed out. It has been applied — please verify no duplicate charge or retry confusion occurred. Receipt: {details.MpesaReceiptNumber}, CheckoutRequestId: {checkoutRequestId}",
                        "payment");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send late-success-after-timeout notification");
                }
            }

            if (payment.Tenant != null && !string.IsNullOrEmpty(details.MpesaReceiptNumber))
            {
                try
                {
                    await _emailService.SendPaymentConfirmationEmailAsync(
                        payment.Tenant.Email,
                        payment.Tenant.FirstName,
                        details.MpesaReceiptNumber,
                        amounts.Paid,
                        itemizedBreakdown,
                        payment.House!.HouseNumber,
                        payment.House.Flat?.FlatName ?? "",
                        DateTime.UtcNow,
                        rewardResult?.Points,
                        rewardResult?.NewBalance,
                        payment.Tenant.Id.ToString(), true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send payment confirmation email");
                }
            }

            // Forced (preference-bypassing) in-app, push and email to the tenant, and to the staff member who started a pay-on-behalf.
            await NotifyAttemptOutcomeAsync(payment, checkoutAttempt, AttemptStatuses.Success, "0", details.MpesaReceiptNumber, netCollected);

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin,
                            NotificationAudience.Secretary, NotificationAudience.Manager,
                            NotificationAudience.Accountant },
                    $"Payment received: KES {netCollected:N2} from {payment.Tenant?.FirstName} {payment.Tenant?.LastName} — Receipt {receiptText}",
                    "payment");

                if (payment.LandlordId.HasValue)
                {
                    await _notificationService.SendToUserAsync(
                        payment.LandlordId.Value.ToString(),
                        $"Rent payment of KES {netCollected:N2} received for House {payment.House?.HouseNumber}. Receipt: {receiptText}",
                        "payment");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send payment notifications");
            }
        }
        else if (details.IsCancelled)
        {
            // Only the row's current attempt owns RequestedDistributionAmount — a late failure for a
            // superseded attempt must not wipe the value a newer in-flight push depends on.
            if (!isSupersededAttempt)
                payment.RequestedDistributionAmount = null;

            if (checkoutAttempt != null)
            {
                checkoutAttempt.AttemptStatus = "Cancelled";
                checkoutAttempt.ResultCode = details.ResultCode.ToString();
                checkoutAttempt.ResultDesc = details.ResultDescription;
                checkoutAttempt.RetryCount++;
                failedStatusToTell = AttemptStatuses.Cancelled;
                failedCodeToTell = checkoutAttempt.ResultCode;
            }
        }
        else
        {
            if (!isSupersededAttempt)
                payment.RequestedDistributionAmount = null;

            if (checkoutAttempt != null)
            {
                var mappedDesc = details.ResultCode switch
                {
                    1 or 1001 => "Insufficient M-Pesa balance",
                    1002 => "M-Pesa transaction limit exceeded",
                    2001 => "Wrong M-Pesa PIN entered",
                    1037 => "Payment timed out — phone not reached",
                    _ => !string.IsNullOrWhiteSpace(details.ResultDescription) ? details.ResultDescription : "Payment failed"
                };
                checkoutAttempt.AttemptStatus = "Failed";
                checkoutAttempt.ResultCode = details.ResultCode.ToString();
                checkoutAttempt.ResultDesc = mappedDesc;
                checkoutAttempt.RetryCount++;
                failedStatusToTell = AttemptStatuses.Failed;
                failedCodeToTell = checkoutAttempt.ResultCode;
            }
        }

        if (checkoutAttempt != null)
        {
            checkoutAttempt.ProcessedAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync();

        // M-Pesa itself said this prompt did not go through. A late answer for an older, superseded prompt is not worth a message.
        if (failedStatusToTell != null && !isSupersededAttempt)
            await NotifyAttemptOutcomeAsync(payment, checkoutAttempt, failedStatusToTell, failedCodeToTell, null, null);

        // Unconditional final save for this method — covers the OccupancyStatus=Occupied write above
        // regardless of which branch (initial payment / partial / cancelled / failed) actually ran.
        await _cacheHelper.InvalidatePublicListingsCacheAsync();
    }

    /// <summary>
    /// The house status after a rent row changed (<see cref="HouseStatusPlan"/>): null when the row is a month paid ahead,
    /// which leaves the status as it is. Uses this row's new figures and the tenant's other rent rows in the current tenancy.
    /// </summary>
    private async Task<PaymentStatus?> HouseStatusAfterAsync(PaymentRecord payment)
    {
        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC
        if (HouseStatusPlan.IsAhead(payment.Year, payment.Month, now)) return null;
        var others = await _context.Payments.AsNoTracking()
            .Where(p => p.TenantId == payment.TenantId && p.HouseId == payment.HouseId && p.TenancyCycle == payment.TenancyCycle
                        && p.Id != payment.Id && !p.IsInitialPayment && !p.IsDeleted)
            .Select(p => new HouseStatusPlan.DueRow(p.Year, p.Month, p.AmountPaid, p.Balance, p.DueDate))
            .ToListAsync();
        others.Add(new HouseStatusPlan.DueRow(payment.Year, payment.Month, payment.AmountPaid, payment.Balance, payment.DueDate));
        return HouseStatusPlan.For(others, now);
    }

    /// <summary>Tells the tenant (and the staff member who started it) how a complaint-charge or vacate prompt ended: in-app, push and email, ignoring preferences.</summary>
    private async Task NotifyOutcomeAsync(Guid tenantId, Guid? staffUserId, string status, string? resultCode, DateTime created,
        string? receipt, decimal? amount, string label, string? entityType, Guid? entityId)
    {
        try
        {
            var t = await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == tenantId)
                .Select(x => new { x.FirstName, x.LastName }).FirstOrDefaultAsync();
            var name = $"{t?.FirstName} {t?.LastName}".Trim();
            if (name.Length == 0) name = "the tenant";
            var outcome = PaymentAttemptOutcome.Describe(status, resultCode, created, DateTime.UtcNow, receipt);
            var notice = PaymentNoticeText.Build(outcome, amount, label, name);
            if (notice == null) return;
            await new PaymentOutcomeNotifier(_context, _notificationService, _emailService, _logger)
                .NotifyAsync(tenantId, staffUserId, notice, entityType, entityId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not send the payment notice for tenant {TenantId}", tenantId);
        }
    }

    /// <summary>
    /// Tells the tenant (and the staff member who started a pay-on-behalf) how an attempt ended, by in-app message, push and email,
    /// ignoring notification preferences. Wording comes from <see cref="PaymentAttemptOutcome"/> so every screen and message agrees.
    /// </summary>
    private Task NotifyAttemptOutcomeAsync(PaymentRecord payment, PaymentCheckoutAttempt? attempt, string status, string? resultCode, string? receipt, decimal? amount)
    {
        var tenantName = $"{payment.Tenant?.FirstName} {payment.Tenant?.LastName}".Trim();
        if (tenantName.Length == 0) tenantName = "the tenant";
        var outcome = PaymentAttemptOutcome.Describe(status, resultCode, attempt?.CreatedAt ?? DateTime.UtcNow, DateTime.UtcNow, receipt, attempt?.ResultDesc);
        var notice = PaymentNoticeText.Build(outcome, amount, $"House {payment.House?.HouseNumber}", tenantName);
        if (notice == null) return Task.CompletedTask;
        return new PaymentOutcomeNotifier(_context, _notificationService, _emailService, _logger)
            .NotifyAsync(payment.TenantId, attempt?.InitiatedByUserId, notice, "Payment", payment.Id);
    }

    public async Task<STKQueryResponse> QueryPaymentStatusAsync(string checkoutRequestId)
    {
        return await _mpesaService.QuerySTKStatusAsync(checkoutRequestId);
    }

    public async Task<List<PaymentRecord>> GetTenantPaymentHistoryAsync(Guid tenantId)
    {
        return await _context.Payments
            .Include(p => p.House)
            .ThenInclude(h => h!.Flat)
            .Where(p => p.TenantId == tenantId)
            .OrderByDescending(p => p.Year).ThenByDescending(p => p.Month)
            .ToListAsync();
    }

    public async Task<List<PaymentRecord>> GetHousePaymentHistoryAsync(Guid houseId)
    {
        return await _context.Payments
            .Include(p => p.Tenant)
            .Where(p => p.HouseId == houseId)
            .OrderByDescending(p => p.Year).ThenByDescending(p => p.Month)
            .ToListAsync();
    }

    public async Task<PaymentRecord?> GetCurrentMonthPaymentAsync(Guid tenantId)
    {
        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC
        return await _context.Payments
            .Where(p => p.TenantId == tenantId &&
                        p.Month == now.Month &&
                        p.Year == now.Year &&
                        !p.IsInitialPayment)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
    }

    public async Task GenerateMonthlyPaymentsAsync()
    {
        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC
        _logger.LogInformation("Generating monthly payments for {Month}/{Year}", now.Month, now.Year);

        var duePriceChanges = await _context.PendingRentChanges
            .Where(pc => pc.AppliedAt == null && (pc.EffectiveYear < now.Year || (pc.EffectiveYear == now.Year && pc.EffectiveMonth <= now.Month)))
            .ToListAsync();
        foreach (var change in duePriceChanges)
        {
            var house = await _context.Houses.Include(h => h.Flat).FirstOrDefaultAsync(h => h.Id == change.HouseId);
            if (house != null)
            {
                house.RentFee = change.NewRentFee;
                house.DepositFee = change.NewDepositFee;
            }
            change.AppliedAt = DateTime.UtcNow;

            if (house != null)
            {
                var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.HouseId == house.Id && t.IsActive);
                if (tenant != null)
                {
                    try
                    {
                        await _emailService.SendRentNowEffectiveEmailAsync(tenant.Email, tenant.FirstName, house.HouseNumber, change.NewRentFee, change.NewDepositFee, tenant.Id.ToString(), true);
                        await _notificationService.SendForcedToUserAsync(tenant.Id.ToString(), $"Your rent for House {house.HouseNumber} is now KES {change.NewRentFee:N2}, effective this month.", "rent_change");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to send rent-now-effective notification to tenant {TenantId} for house {HouseId}", tenant.Id, house.Id);
                    }
                }

                if (house.Flat?.LandlordId != null)
                {
                    try
                    {
                        await _notificationService.SendForcedToUserAsync(house.Flat.LandlordId.ToString(), $"Rent for House {house.HouseNumber} in {house.Flat.FlatName} is now KES {change.NewRentFee:N2}, effective this month.", "rent_change");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to notify landlord of rent-now-effective change for house {HouseId}", house.Id);
                    }
                }
            }
        }
        if (duePriceChanges.Any())
            await _context.SaveChangesAsync();

        // Bring months already billed into line with every rent change: unpaid months from a change's effective month
        // get its rent (months paid in full stay as paid). Catches rows created at the old rent before a change was
        // scheduled or applied. Safe to repeat.
        var (rebilled, overpaidRows) = await RentChangeBilling.RebillAllAsync(_context);
        foreach (var row in overpaidRows)
            _logger.LogError("Rent change: payment {PaymentId} (house {HouseId}, {Month}/{Year}) already has KES {Paid:N2} paid, more than the new rent; left at its old amount. Needs review.",
                row.Id, row.HouseId, row.Month, row.Year, row.AmountPaid);
        if (rebilled > 0)
        {
            await _context.SaveChangesAsync();
            _logger.LogInformation("Rent change: {Count} unpaid month(s) re-billed at the current scheduled rent", rebilled);
        }

        var tenants = await _context.Tenants
            .Include(t => t.House)
            .ThenInclude(h => h!.Flat)
            .Where(t => t.HouseId != null && !t.IsDeleted && t.HasCompletedInitialPayment
                && (t.TenantStatus == TenantStatus.Active || t.TenantStatus == TenantStatus.Pending))
            .ToListAsync();

        var nowYm = new RentMonthPlan.YearMonth(now.Year, now.Month);
        var addedLate = new List<string>();

        foreach (var tenant in tenants)
        {
            try
            {
                // An initial-payment row counts: its rent portion already covers the move-in month.
                var rowsOnHouse = await _context.Payments
                    .Where(p => p.TenantId == tenant.Id && p.TenancyCycle == tenant.TenancyCycle
                        && p.HouseId == tenant.HouseId && !p.IsDeleted)
                    .Select(p => new { p.Year, p.Month })
                    .ToListAsync();
                var existing = rowsOnHouse.Select(r => new RentMonthPlan.YearMonth(r.Year, r.Month)).ToList();
                RentMonthPlan.YearMonth? firstRow = existing.Count == 0 ? null : existing.MinBy(e => e.Index);

                // Only an approved notice changes billing (2 Jan 2027): a notice still waiting for approval bills as usual.
                var activeVacate = await _vacateOwedCalculator.GetActiveApprovedVacateRequestAsync(tenant.Id);

                RentMonthPlan.YearMonth? lease = tenant.LeaseStartMonth.HasValue && tenant.LeaseStartYear.HasValue
                    ? new RentMonthPlan.YearMonth(tenant.LeaseStartYear.Value, tenant.LeaseStartMonth.Value) : null;
                RentMonthPlan.YearMonth? vacate = activeVacate == null ? null
                    : new RentMonthPlan.YearMonth(activeVacate.VacateYear, activeVacate.VacateMonth);

                var coveredMonths = activeVacate is { SitDeposit: true } ? Math.Max(1, activeVacate.DepositMonthsCovered) : 0;
                var months = RentMonthPlan.MonthsToCreate(nowYm, lease, firstRow, existing, vacate, coveredMonths);
                if (months.Count == 0) continue;

                var house = tenant.House!;
                var flat = house.Flat!;

                foreach (var ym in months)
                {
                    var late = ym.Index < nowYm.Index;
                    var rentDueDay = Math.Min(flat.RentDueDay, DateTime.DaysInMonth(ym.Year, ym.Month));
                    var dueDate = new DateTime(ym.Year, ym.Month, rentDueDay);

                    // A month before an applied rent change keeps the old rent (finding #0a).
                    var totalDue = (await _vacateOwedCalculator.PriceForMonthAsync(house, ym.Month, ym.Year)).Rent;
                    var creditApplied = 0m;

                    // Read after the previous month was saved, so one credit is never spent twice.
                    var existingCredit = await GetRemainingCreditAsync(tenant.Id);
                    if (existingCredit > 0)
                    {
                        creditApplied = Math.Min(existingCredit, totalDue);
                    }

                    var payment = new PaymentRecord
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenant.Id,
                        HouseId = house.Id,
                        FlatId = flat.Id,
                        LandlordId = flat.LandlordId,
                        Amount = totalDue,
                        AmountPaid = creditApplied,
                        Balance = totalDue - creditApplied,
                        RentAmount = totalDue,
                        ServiceChargeAmount = 0m,
                        CreditApplied = creditApplied > 0 ? creditApplied : null,
                        PaymentStatus = creditApplied >= totalDue
                            ? PaymentTransactionStatus.Paid
                            : creditApplied > 0
                                ? PaymentTransactionStatus.PartiallyPaid
                                : PaymentTransactionStatus.Pending,
                        PaymentType = PaymentType.Rent,
                        PhoneNumber = tenant.PhoneNumber,
                        DueDate = dueDate,
                        Month = ym.Month,
                        Year = ym.Year,
                        TenancyCycle = tenant.TenancyCycle,
                        Description = late ? $"Monthly rent - {ym} (added late)" : $"Monthly rent - {ym}",
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };

                    await _context.Payments.AddAsync(payment);
                    await _context.SaveChangesAsync();
                    if (late) addedLate.Add($"{tenant.FirstName} {tenant.LastName} (House {house.HouseNumber}): {ym}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to generate payment for tenant {TenantId}", tenant.Id);
                // Drop anything unsaved for this tenant so it cannot be written under the next one.
                foreach (var e in _context.ChangeTracker.Entries<PaymentRecord>().Where(e => e.State == EntityState.Added).ToList())
                    e.State = EntityState.Detached;
            }
        }

        await _context.SaveChangesAsync();

        if (addedLate.Count > 0)
        {
            _logger.LogWarning("Added {Count} missing rent rows: {Rows}", addedLate.Count, string.Join("; ", addedLate));
            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin, NotificationAudience.Manager, NotificationAudience.Accountant },
                    MissingMonthsNotice(addedLate),
                    "payment");
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to notify staff about added rent months"); }
        }
    }

    /// <summary>
    /// The staff notice about back-filled months. Notifications hold at most 500 characters, so it names as many
    /// rows as fit and counts the rest; the full list is in the API log.
    /// </summary>
    public static string MissingMonthsNotice(IReadOnlyList<string> rows)
    {
        const int Max = 500;
        var head = $"{rows.Count} missing rent month{(rows.Count == 1 ? "" : "s")} added: ";
        var tail = ". Find them under Rent Payments with status Pending, marked \"added late\". They turn overdue after 24 hours if unpaid.";
        var shown = new List<string>();
        foreach (var r in rows)
        {
            var more = rows.Count - shown.Count - 1;
            var candidate = head + string.Join("; ", shown.Append(r)) + (more > 0 ? $"; and {more} more" : "") + tail;
            if (candidate.Length > Max) break;
            shown.Add(r);
        }
        var rest = rows.Count - shown.Count;
        var text = head + string.Join("; ", shown) + (rest > 0 ? (shown.Count > 0 ? "; and " : "") + $"{rest} more" : "") + tail;
        return text.Length <= Max ? text : text[..Max];
    }

    private async Task<decimal> GetRemainingCreditAsync(Guid tenantId)
    {
        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant == null) return 0;

        var totalPaid = await _context.Payments
            .Where(p => p.TenantId == tenantId && p.TenancyCycle == tenant.TenancyCycle && !p.IsDeleted)
            .SumAsync(p => p.AmountPaid);

        var totalDue = await _context.Payments
            .Where(p => p.TenantId == tenantId
                && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted
                && p.PaymentStatus != PaymentTransactionStatus.Cancelled
                && p.PaymentStatus != PaymentTransactionStatus.Failed)
            .SumAsync(p => p.Amount);

        return Math.Max(0, totalPaid - totalDue);
    }

    // Money the tenant has paid that a vacate effective at the anchor month makes unusable. Rows are split at
    // the anchor month into two disjoint sets so nothing is counted twice:
    //  - rows dated AFTER the anchor month: all AmountPaid (overpayments materialise as future-dated rows);
    //  - rows up to and including the anchor month: any loose credit left over, using GetRemainingCreditAsync's
    //    paid-minus-due formula restricted to those rows. Running that formula over all rows would let a
    //    partially-prepaid future row's unpaid balance net against real credit.
    // The anchor is the vacate month at settlement/request time, or the current month before one is chosen.
    // The result never grows as the anchor moves later, so a later vacate month can only shrink it.
    public async Task<decimal> GetForfeitableAdvanceAsync(
        Guid tenantId, Guid houseId, int tenancyCycle, int vacateMonth, int vacateYear, int depositMonthsCovered = 0)
    {
        var cycleRows = _context.Payments.Where(p =>
            p.TenantId == tenantId
            && p.HouseId == houseId
            && p.TenancyCycle == tenancyCycle
            && !p.IsDeleted);

        // A sitting tenant's deposit covers the last N months up to the moving-out month (2 Jan 2027), so rent paid
        // for those months is money paid ahead too, like months after the moving-out month. That includes the rent
        // part of the first payment when its month is one of them; the deposit part of it never counts.
        var lastBilled = vacateYear * 12 + vacateMonth - Math.Max(0, depositMonthsCovered);
        var lastBilledYear = (lastBilled - 1) / 12;
        var lastBilledMonth = (lastBilled - 1) % 12 + 1;

        var paidAfterVacate = await cycleRows
            .Where(p => !p.IsInitialPayment
                && (p.Year > lastBilledYear || (p.Year == lastBilledYear && p.Month > lastBilledMonth)))
            .SumAsync(p => p.AmountPaid);

        var initialInCovered = await cycleRows
            .Where(p => p.IsInitialPayment
                && (p.Year > lastBilledYear || (p.Year == lastBilledYear && p.Month > lastBilledMonth)))
            .Select(p => new { p.AmountPaid, p.DepositAmount })
            .ToListAsync();
        paidAfterVacate += initialInCovered.Sum(p => Math.Max(0m, p.AmountPaid - (p.DepositAmount ?? 0m)));

        var throughVacate = cycleRows
            .Where(p => p.Year < lastBilledYear || (p.Year == lastBilledYear && p.Month <= lastBilledMonth));
        var paidThroughVacate = await throughVacate.SumAsync(p => p.AmountPaid);
        var dueThroughVacate = await throughVacate
            .Where(p => p.PaymentStatus != PaymentTransactionStatus.Cancelled
                && p.PaymentStatus != PaymentTransactionStatus.Failed)
            .SumAsync(p => p.Amount);

        return paidAfterVacate + Math.Max(0, paidThroughVacate - dueThroughVacate);
    }

    public Task<VacateRequest?> GetActiveApprovedVacateRequestAsync(Guid tenantId)
        => _vacateOwedCalculator.GetActiveApprovedVacateRequestAsync(tenantId);

    public Task<VacateOwedBreakdown> GetOwedThroughMonthAsync(
        Guid tenantId, Guid houseId, int tenancyCycle, int throughMonth, int throughYear)
        => _vacateOwedCalculator.GetOwedThroughMonthAsync(tenantId, houseId, tenancyCycle, throughMonth, throughYear);

    public async Task SendRentChangeRemindersAsync()
    {
        var now = ShmsBackend.Api.Utilities.Eat.Now;   // Nairobi calendar (month, due dates); timestamps stay UTC
        _logger.LogInformation("Checking for rent change reminders due on {Date}", now.Date);

        var pendingReminders = await _context.PendingRentChanges
            .Where(pc => pc.AppliedAt == null && pc.ReminderSentAt == null)
            .ToListAsync();

        foreach (var change in pendingReminders)
        {
            var effectiveDate = new DateTime(change.EffectiveYear, change.EffectiveMonth, 1);
            var daysUntil = (effectiveDate - now.Date).TotalDays;
            if (daysUntil < 0 || daysUntil > 7)
                continue;

            var house = await _context.Houses.Include(h => h.Flat).FirstOrDefaultAsync(h => h.Id == change.HouseId);

            if (house != null)
            {
                // Same deterministic resolution HouseReportBuilder.cs uses: a house can briefly carry
                // both an outgoing (SettlingVacate) and an incoming pre-registered tenant at once, so
                // IsActive alone can't disambiguate — order by CreatedAt and prefer non-SettlingVacate.
                var houseTenantCandidates = await _context.Tenants
                    .Where(t => t.HouseId == house.Id)
                    .OrderByDescending(t => t.CreatedAt)
                    .ToListAsync();
                var tenant = houseTenantCandidates.FirstOrDefault(t => t.TenantStatus != TenantStatus.SettlingVacate)
                    ?? houseTenantCandidates.FirstOrDefault();
                if (tenant != null)
                {
                    try
                    {
                        await _emailService.SendRentChangeReminderEmailAsync(tenant.Email, tenant.FirstName, house.HouseNumber, change.NewRentFee, change.EffectiveMonth, change.EffectiveYear);
                        await _notificationService.SendForcedToUserAsync(tenant.Id.ToString(), $"Reminder: starting {change.EffectiveMonth}/{change.EffectiveYear}, your rent for House {house.HouseNumber} will change to KES {change.NewRentFee:N2}.", "rent_change");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to send rent-change reminder to tenant {TenantId} for house {HouseId}", tenant.Id, house.Id);
                    }
                }

                if (house.Flat?.LandlordId != null)
                {
                    try
                    {
                        await _notificationService.SendForcedToUserAsync(house.Flat.LandlordId.ToString(), $"Reminder: starting {change.EffectiveMonth}/{change.EffectiveYear}, rent for House {house.HouseNumber} in {house.Flat.FlatName} will change to KES {change.NewRentFee:N2}.", "rent_change");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to notify landlord of rent-change reminder for house {HouseId}", house.Id);
                    }
                }
            }

            change.ReminderSentAt = DateTime.UtcNow;
        }

        if (pendingReminders.Any())
            await _context.SaveChangesAsync();
    }

    public async Task CheckOverduePaymentsAsync()
    {
        // Overdue from the day after the due date, no 3-day wait (26 Dec 2026). Due dates are Nairobi dates;
        // graceCutoff below compares UTC CreatedAt.
        var overdueThreshold = ShmsBackend.Api.Utilities.Eat.Today;
        var graceCutoff = DateTime.UtcNow.AddHours(-24);
        _logger.LogInformation("Checking overdue payments, threshold: {Threshold}", overdueThreshold);

        var overduePayments = (await _context.Payments
            .Include(p => p.Tenant)
            .Include(p => p.House)
            .ThenInclude(h => h!.Flat)
            .Where(p => (p.PaymentStatus == PaymentTransactionStatus.Pending || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid) &&
                        p.DueDate < overdueThreshold &&
                        // A row added less than 24 hours ago (e.g. a missed month filled in late) gets a day's grace
                        // before overdue notices, so staff can review or delete it first.
                        p.CreatedAt < graceCutoff &&
                        !p.IsDeleted)
            .ToListAsync())
            .Where(p => p.Tenant != null && p.TenancyCycle == p.Tenant.TenancyCycle)
            .ToList();

        var groups = overduePayments
            .GroupBy(p => new { p.TenantId, p.HouseId })
            .ToList();

        foreach (var group in groups)
        {
            var orderedRows = group.OrderBy(p => p.Year).ThenBy(p => p.Month).ToList();

            foreach (var payment in orderedRows)
            {
                payment.PaymentStatus = PaymentTransactionStatus.Overdue;
                payment.UpdatedAt = DateTime.UtcNow;
            }

            var breakdown = orderedRows
                .Select(p => (MonthLabel: new DateTime(p.Year, p.Month, 1).ToString("MMMM yyyy"), Balance: p.Balance))
                .ToList();
            var totalArrears = orderedRows.Sum(p => p.Balance);

            var firstRow = orderedRows.First();
            var house = firstRow.House;
            if (house != null && !await _context.Tenants.AnyAsync(t => t.Id == firstRow.TenantId && t.TenantStatus == TenantStatus.SettlingVacate))
            {
                house.PaymentStatus = PaymentStatus.Overdue;
                house.UpdatedAt = DateTime.UtcNow;
            }

            var tenant = firstRow.Tenant;
            if (tenant != null)
            {
                try
                {
                    await _emailService.SendPaymentOverdueEmailAsync(
                        tenant.Email,
                        tenant.FirstName,
                        breakdown,
                        totalArrears,
                        house?.HouseNumber ?? "",
                        house?.Flat?.FlatName ?? "",
                        tenant.Id.ToString(), true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send overdue email for tenant {TenantId}", tenant.Id);
                }

                if (house?.Flat?.LandlordId != null)
                {
                    try
                    {
                        await _notificationService.SendToUserAsync(
                            house.Flat.LandlordId.ToString(),
                            $"Rent for House {house.HouseNumber} has KES {totalArrears:N2} in overdue arrears across {orderedRows.Count} month(s).",
                            "payment");
                    }
                    catch { }
                }
            }
        }

        await _context.SaveChangesAsync();
        _logger.LogInformation("Marked {Count} payments as overdue", overduePayments.Count);
    }

    public async Task<VacateSettlementResult> CalculateVacateSettlementAsync(Guid vacateRequestId)
    {
        var vacateRequest = await _context.VacateRequests
            .Include(v => v.InspectionLines)
            .FirstOrDefaultAsync(v => v.Id == vacateRequestId);
        if (vacateRequest == null) throw new InvalidOperationException("Vacate request not found.");

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == vacateRequest.TenantId);
        if (tenant == null) throw new InvalidOperationException("Tenant not found.");

        var house = await _context.Houses.FirstOrDefaultAsync(h => h.Id == vacateRequest.HouseId);
        // The deposit this tenant actually paid: what their initial payment billed (2 Jan 2027). The house's
        // current deposit can have changed since (rent change, new deposit months) and only applies to new tenants.
        var paidDeposit = await _context.Payments
            .Where(p => p.TenantId == tenant.Id && p.IsInitialPayment && p.TenancyCycle == tenant.TenancyCycle && !p.IsDeleted)
            .Select(p => p.DepositAmount).FirstOrDefaultAsync();
        var depositFee = paidDeposit ?? house?.DepositFee ?? 0m;

        var hasRealInitialPayment = await _context.Payments.AnyAsync(p =>
            p.TenantId == tenant.Id && p.IsInitialPayment && p.TenancyCycle == tenant.TenancyCycle && !p.IsDeleted);
        if (!hasRealInitialPayment && tenant.DepositAlreadySitting.HasValue)
        {
            depositFee = tenant.DepositAlreadySitting.Value ? (tenant.ExternalDepositAmount ?? 0m) : 0m;
        }

        var totalDamages = vacateRequest.InspectionLines.Sum(l => l.AssessedAmount ?? 0m);
        var totalOwed = totalDamages;

        var coveredMonths = vacateRequest.SitDeposit ? Math.Max(1, vacateRequest.DepositMonthsCovered) : 0;
        var advanceBalance = await GetForfeitableAdvanceAsync(
            vacateRequest.TenantId, vacateRequest.HouseId, vacateRequest.TenancyCycle,
            vacateRequest.VacateMonth, vacateRequest.VacateYear, coveredMonths);
        var advanceAppliedToDamages = Math.Min(advanceBalance, totalOwed);
        var advanceForfeitedUnused = advanceBalance - advanceAppliedToDamages;
        var remainingAfterAdvance = Math.Max(0, totalOwed - advanceBalance);

        decimal depositApplied;
        decimal remainingAfterDeposit;
        decimal depositRefund = 0m;

        if (vacateRequest.SitDeposit)
        {
            // A sitting tenant's deposit has already paid their last N months (2 Jan 2027, fixes V2: it was being
            // used a second time for damages). Damages are paid by the tenant, after any money paid ahead.
            depositApplied = 0m;
            remainingAfterDeposit = remainingAfterAdvance;
        }
        else
        {
            depositApplied = Math.Min(depositFee, remainingAfterAdvance);
            remainingAfterDeposit = Math.Max(0, remainingAfterAdvance - depositFee);
            depositRefund = Math.Max(0, depositFee - remainingAfterAdvance);
        }

        if (advanceBalance > 0)
        {
            _context.VacateForfeitedAdvances.Add(new VacateForfeitedAdvance
            {
                VacateRequestId = vacateRequest.Id,
                TenantId = vacateRequest.TenantId,
                HouseId = vacateRequest.HouseId,
                FlatId = vacateRequest.FlatId,
                LandlordId = vacateRequest.LandlordId,
                TotalAdvanceAmount = advanceBalance,
                AmountAppliedToDamages = advanceAppliedToDamages,
                AmountForfeitedUnused = advanceForfeitedUnused
            });
        }

        string direction;
        decimal settlementAmount;
        string description;

        // Spell out the sum so the tenant can see why the amount differs from the damages
        // (26 Dec 2026: "the amount is 11 and we paid 1, I don't understand"). Whole shillings.
        var advanceText = advanceAppliedToDamages > 0 ? $", less KES {advanceAppliedToDamages:N0} from your advance payment" : "";
        var depositText = depositFee > 0 && !vacateRequest.SitDeposit ? $", less your KES {depositFee:N0} deposit" : "";

        if (remainingAfterDeposit > 0)
        {
            direction = "TenantOwes";
            settlementAmount = remainingAfterDeposit;
            description = $"Damages KES {totalDamages:N0}{advanceText}{depositText}. Left to pay: KES {remainingAfterDeposit:N0}.";
        }
        else if (depositRefund > 0)
        {
            direction = "ManagementOwes";
            settlementAmount = depositRefund;
            description = totalDamages > 0
                ? $"Your KES {depositFee:N0} deposit, less KES {(totalDamages - advanceAppliedToDamages):N0} for damages{(advanceAppliedToDamages > 0 ? $" (KES {advanceAppliedToDamages:N0} more was taken from your advance payment)" : "")}. Refund to you: KES {depositRefund:N0}."
                : $"No damages. Your KES {depositFee:N0} deposit is refunded in full.";
        }
        else
        {
            direction = "Settled";
            settlementAmount = 0m;
            description = totalDamages > 0
                ? $"Damages KES {totalDamages:N0}{advanceText}{depositText}. Nothing left to pay and no refund."
                : "No damages and no deposit to refund. Nothing to pay.";
        }

        _context.VacateSettlements.Add(new VacateSettlement
        {
            VacateRequestId = vacateRequest.Id,
            LandlordId = vacateRequest.LandlordId,
            TenantId = vacateRequest.TenantId,
            HouseId = vacateRequest.HouseId,
            FlatId = vacateRequest.FlatId,
            Direction = direction,
            Amount = settlementAmount,
            Description = description
        });

        await _context.SaveChangesAsync();

        return new VacateSettlementResult
        {
            TotalDamages = totalDamages,
            DepositApplied = depositApplied,
            DepositRefunded = depositRefund,
            AdvanceApplied = advanceAppliedToDamages,
            AdvanceForfeited = advanceForfeitedUnused,
            Direction = direction,
            FinalAmount = settlementAmount
        };
    }
}

public class VacateSettlementResult
{
    public decimal TotalDamages { get; set; }
    public decimal DepositApplied { get; set; }
    public decimal DepositRefunded { get; set; }
    public decimal AdvanceApplied { get; set; }
    public decimal AdvanceForfeited { get; set; }
    public string Direction { get; set; } = string.Empty;
    public decimal FinalAmount { get; set; }
}

public class VacateOwedBreakdown
{
    public decimal Overdue { get; set; }
    public decimal Remaining { get; set; }
    public decimal Total { get; set; }
}
