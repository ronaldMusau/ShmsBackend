using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Models.DTOs.Tenant;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Enums;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Repositories.Interfaces;

namespace ShmsBackend.Api.Services.Portal;

public class TenantService : ITenantService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<TenantService> _logger;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly IFrontendUrlService _frontendUrlService;
    private readonly IAgreementService _agreementService;
    private readonly IPaymentService _paymentService;
    private readonly ShmsDbContext _context;
    private readonly ICacheHelper _cacheHelper;
    private readonly ShmsBackend.Api.Services.Auth.ISessionStore _sessions;

    public TenantService(
        IUnitOfWork unitOfWork,
        ILogger<TenantService> logger,
        IEmailService emailService,
        INotificationService notificationService,
        IFrontendUrlService frontendUrlService,
        IAgreementService agreementService,
        IPaymentService paymentService,
        ShmsDbContext context,
        ICacheHelper cacheHelper,
        ShmsBackend.Api.Services.Auth.ISessionStore sessions)
    {
        _sessions = sessions;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _emailService = emailService;
        _notificationService = notificationService;
        _frontendUrlService = frontendUrlService;
        _agreementService = agreementService;
        _paymentService = paymentService;
        _context = context;
        _cacheHelper = cacheHelper;
    }

    // A new tenant can't overlap the one moving out (2 Jan 2027): their first month is the month after the
    // moving-out month at the earliest. Both tenants would otherwise be billed for the same month.
    private static void EnsureStartsAfterMovingOut(int month, int year, VacateRequest? movingOut)
    {
        if (movingOut == null) return;
        var firstFree = movingOut.VacateYear * 12 + movingOut.VacateMonth + 1;
        if (year * 12 + month < firstFree)
            throw new InvalidOperationException("The current tenant is moving out at the end of "
                + new DateTime(movingOut.VacateYear, movingOut.VacateMonth, 1).ToString("MMMM yyyy")
                + ". The new tenant's first month must be after that.");
    }

    public async Task<Tenant> CreateAsync(CreateTenantDto dto)
    {
        // A tenant is someone in a house (Ronald, 2 Jan 2027): the flat and house are required, and the flat must
        // have its location, so no tenant is made without a house or placed in a flat with no county/ward.
        if (!dto.HouseId.HasValue)
            throw new InvalidOperationException("Pick the flat and the house for this tenant.");
        var place = await _context.Houses.AsNoTracking().Where(h => h.Id == dto.HouseId.Value)
            .Select(h => new { h.Flat!.County, h.Flat.Constituency, h.Flat.Ward }).FirstOrDefaultAsync();
        if (place == null)
            throw new InvalidOperationException("House not found.");
        if (string.IsNullOrWhiteSpace(place.County) || string.IsNullOrWhiteSpace(place.Constituency) || string.IsNullOrWhiteSpace(place.Ward))
            throw new InvalidOperationException("This flat has no location yet. Add its county, constituency and ward on Edit Flat first.");

        var existing = await _unitOfWork.Tenants.GetByEmailAsync(dto.Email);
        if (existing != null)
            throw new InvalidOperationException($"Tenant with email {dto.Email} already exists");

        var deleted = await _unitOfWork.Tenants.GetDeletedByEmailAsync(dto.Email);
        if (deleted != null)
        {
            deleted.FirstName = dto.FirstName;
            deleted.LastName = dto.LastName;
            deleted.PhoneNumber = dto.PhoneNumber;
            deleted.NationalId = dto.NationalId;
            deleted.DateOfBirth = dto.DateOfBirth;
            deleted.EmergencyContactName = dto.EmergencyContactName;
            deleted.EmergencyContactPhone = dto.EmergencyContactPhone;
            VacateRequest? revivalApprovedVacate = null;
            if (dto.HouseId.HasValue)
            {
                // Only a notice that is still open counts (2 Jan 2027): a closed one from an earlier tenancy
                // (the tenant came back to the same house) must not make an occupied house look free.
                revivalApprovedVacate = await _context.VacateRequests
                    .Where(r => r.HouseId == dto.HouseId && !r.IsDeleted && r.NoticeApprovedAt != null && r.ClosedAt == null && r.Status != "Cancelled" && r.Status != "Closed")
                    .OrderByDescending(r => r.CreatedAt)
                    .FirstOrDefaultAsync();

                // Pre-registration is allowed once the house has an Approved vacate request, even before
                // the outgoing tenant's status has flipped to SettlingVacate — but only THAT specific
                // outgoing tenant is excused from the "taken" check; anyone else non-deleted/non-
                // SettlingVacate still blocks a second/duplicate registration, UNLESS that blocker is
                // itself an unpaid, stale pre-registration — those get replaced, not preserved, since
                // no financial record exists for them yet.
                Guid? outgoingTenantIdToExclude = revivalApprovedVacate?.TenantId;
                var blockingTenants = await _context.Tenants
                    .Where(t => t.HouseId == dto.HouseId && !t.IsDeleted && t.TenantStatus != TenantStatus.SettlingVacate
                        && (outgoingTenantIdToExclude == null || t.Id != outgoingTenantIdToExclude))
                    .ToListAsync();

                if (blockingTenants.Any(t => t.HasCompletedInitialPayment))
                    throw new InvalidOperationException("This house already has an active or pending tenant assigned to it.");

                if (blockingTenants.Count > 0)
                {
                    // Completing the loop: a bumped tenant's own SourceExplorerInterestId (if any) was
                    // flipped to Converted when THEY registered — now that they're being replaced
                    // before ever paying, revert that ExplorerInterest back to Pending so the bumped
                    // explorer's row correctly shows a Convert button again, instead of staying stuck
                    // on Converted pointing at a soft-deleted tenant.
                    var staleInterestIds = blockingTenants
                        .Where(t => t.SourceExplorerInterestId.HasValue)
                        .Select(t => t.SourceExplorerInterestId!.Value)
                        .ToList();
                    if (staleInterestIds.Count > 0)
                    {
                        var revertedInterests = await _context.ExplorerInterests
                            .Where(ei => staleInterestIds.Contains(ei.Id))
                            .ToListAsync();
                        foreach (var revertedInterest in revertedInterests)
                            revertedInterest.Status = "Pending";
                    }

                    foreach (var stale in blockingTenants)
                    {
                        stale.IsDeleted = true;
                        stale.DeletedAt = DateTime.UtcNow;
                    }
                    await _context.SaveChangesAsync();
                    _logger.LogInformation(
                        "Replaced {Count} stale unpaid pre-registration(s) on house {HouseId} for revived tenant {Email}",
                        blockingTenants.Count, dto.HouseId, dto.Email);
                }
            }
            deleted.HouseId = dto.HouseId;
            deleted.IsDeleted = false;
            deleted.DeletedAt = null;
            deleted.IsActive = false;
            deleted.TenantStatus = TenantStatus.Inactive;
            deleted.HasCompletedInitialPayment = false;
            deleted.IsEmailVerified = false;
            deleted.TenancyCycle += 1;
            deleted.TemporaryInitialPassword = dto.Password;
            deleted.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password, 12);
            deleted.EmailVerificationToken = null;
            deleted.EmailVerificationTokenExpiry = null;

            // A revived tenant begins a genuinely new tenancy cycle — no state from a prior cycle
            // (lockout counters, stale tokens, old lease/deposit figures, accrued points) should carry
            // forward, even though the underlying row is reused for referential-integrity reasons.
            deleted.PointsBalance = 0;
            deleted.VerificationEmailSentAt = null;
            deleted.DepositAlreadySitting = null;
            deleted.ExternalDepositAmount = null;
            deleted.FailedLoginAttempts = 0;
            deleted.IsLockedOut = false;
            deleted.PasswordResetAttempts = 0;
            deleted.PasswordResetToken = null;
            deleted.PasswordResetTokenExpiry = null;
            await _sessions.EndAllAsync(deleted.Id, ShmsBackend.Api.Services.Auth.SessionKinds.Portal, ShmsBackend.Api.Services.Auth.SessionEndReasons.AccountRevived);
            deleted.PendingEmail = null;

            // LeaseStartMonth/LeaseStartYear: mirror the fresh-signup branch's exact derivation
            // (explicit dto value first, else the day after an approved vacate's month, else null) —
            // not left over from whatever house/lease the prior cycle was on. revivalApprovedVacate was
            // already resolved above for the widened exclusivity check; reused here as-is.
            if (dto.LeaseStartMonth.HasValue && dto.LeaseStartYear.HasValue)
            {
                EnsureStartsAfterMovingOut(dto.LeaseStartMonth.Value, dto.LeaseStartYear.Value, revivalApprovedVacate);
                deleted.LeaseStartMonth = dto.LeaseStartMonth;
                deleted.LeaseStartYear = dto.LeaseStartYear;
            }
            else if (revivalApprovedVacate != null)
            {
                deleted.LeaseStartMonth = revivalApprovedVacate.VacateMonth == 12 ? 1 : revivalApprovedVacate.VacateMonth + 1;
                deleted.LeaseStartYear = revivalApprovedVacate.VacateMonth == 12 ? revivalApprovedVacate.VacateYear + 1 : revivalApprovedVacate.VacateYear;
            }
            else
            {
                deleted.LeaseStartMonth = null;
                deleted.LeaseStartYear = null;
            }

            // A new tenancy cycle requires signing a fresh agreement — a stale Verified/Rejected status
            // (with its old rejection reason, uploaded file, or verification timestamps) from a prior,
            // unrelated lease should never carry forward into the new one. UserIdDocuments is
            // deliberately NOT touched here — ID photos are permanent identity data for this person,
            // not per-tenancy state, so they're correct to persist across cycles.
            var existingAgreement = await _context.UserAgreements.FirstOrDefaultAsync(a => a.PortalUserId == deleted.Id);
            if (existingAgreement != null)
            {
                existingAgreement.Status = AgreementStatus.NotSent;
                existingAgreement.RejectionReason = null;
                existingAgreement.UploadedFilePath = null;
                existingAgreement.UploadedAt = null;
                existingAgreement.VerifiedByAdminId = null;
                existingAgreement.VerifiedAt = null;
                existingAgreement.LastReminderSentAt = null;
            }

            deleted.SourceExplorerInterestId = dto.SourceExplorerInterestId;

            // Same ordering guarantee as the fresh-signup branch below: flipped in the same
            // SaveChangesAsync call that persists this revived tenant row.
            if (dto.SourceExplorerInterestId.HasValue)
            {
                var sourceInterest = await _context.ExplorerInterests
                    .FirstOrDefaultAsync(ei => ei.Id == dto.SourceExplorerInterestId.Value);
                if (sourceInterest != null)
                    sourceInterest.Status = "Converted";
                else
                    _logger.LogWarning("SourceExplorerInterestId {InterestId} provided for revived tenant {Email} but no matching ExplorerInterest row was found", dto.SourceExplorerInterestId, ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            }

            deleted.UpdatedAt = DateTime.UtcNow;
            await _unitOfWork.Tenants.UpdateAsync(deleted);
            await _unitOfWork.SaveChangesAsync();
            var token = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
                .Replace("+", "-").Replace("/", "_").Replace("=", "");
            deleted.EmailVerificationToken = token;
            deleted.EmailVerificationTokenExpiry = DateTime.UtcNow.AddDays(14);
            await _unitOfWork.SaveChangesAsync();

            return deleted;
        }

        VacateRequest? approvedVacate = null;
        if (dto.HouseId.HasValue)
        {
            // Only a notice that is still open counts (same as the revival branch above).
            approvedVacate = await _context.VacateRequests
                .Where(r => r.HouseId == dto.HouseId && !r.IsDeleted && r.NoticeApprovedAt != null && r.ClosedAt == null && r.Status != "Cancelled" && r.Status != "Closed")
                .OrderByDescending(r => r.CreatedAt)
                .FirstOrDefaultAsync();

            // Same widened exclusivity rule as the revival branch above: an Approved vacate request
            // excuses only its own named outgoing tenant from the "taken" check, not anyone else —
            // unless that blocker is itself an unpaid, stale pre-registration, which gets replaced
            // rather than preserved, since no financial record exists for it yet.
            Guid? outgoingTenantIdToExclude = approvedVacate?.TenantId;
            var blockingTenants = await _context.Tenants
                .Where(t => t.HouseId == dto.HouseId && !t.IsDeleted && t.TenantStatus != TenantStatus.SettlingVacate
                    && (outgoingTenantIdToExclude == null || t.Id != outgoingTenantIdToExclude))
                .ToListAsync();

            if (blockingTenants.Any(t => t.HasCompletedInitialPayment))
                throw new InvalidOperationException("This house already has an active or pending tenant assigned to it.");

            if (blockingTenants.Count > 0)
            {
                // Same loop-closing as the revival branch above: revert the bumped tenant's own
                // ExplorerInterest back to Pending, since it's being replaced before ever paying.
                var staleInterestIds = blockingTenants
                    .Where(t => t.SourceExplorerInterestId.HasValue)
                    .Select(t => t.SourceExplorerInterestId!.Value)
                    .ToList();
                if (staleInterestIds.Count > 0)
                {
                    var revertedInterests = await _context.ExplorerInterests
                        .Where(ei => staleInterestIds.Contains(ei.Id))
                        .ToListAsync();
                    foreach (var revertedInterest in revertedInterests)
                        revertedInterest.Status = "Pending";
                }

                foreach (var stale in blockingTenants)
                {
                    stale.IsDeleted = true;
                    stale.DeletedAt = DateTime.UtcNow;
                }
                await _context.SaveChangesAsync();
                _logger.LogInformation(
                    "Replaced {Count} stale unpaid pre-registration(s) on house {HouseId} for new tenant {Email}",
                    blockingTenants.Count, dto.HouseId, dto.Email);
            }
        }

        int? leaseStartMonth = null;
        int? leaseStartYear = null;
        if (dto.LeaseStartMonth.HasValue && dto.LeaseStartYear.HasValue)
        {
            EnsureStartsAfterMovingOut(dto.LeaseStartMonth.Value, dto.LeaseStartYear.Value, approvedVacate);
            leaseStartMonth = dto.LeaseStartMonth;
            leaseStartYear = dto.LeaseStartYear;
        }
        else if (approvedVacate != null)
        {
            leaseStartMonth = approvedVacate.VacateMonth == 12 ? 1 : approvedVacate.VacateMonth + 1;
            leaseStartYear = approvedVacate.VacateMonth == 12 ? approvedVacate.VacateYear + 1 : approvedVacate.VacateYear;
        }

        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            Email = dto.Email.ToLower().Trim(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password, 12),
            FirstName = dto.FirstName,
            LastName = dto.LastName,
            PhoneNumber = dto.PhoneNumber,
            NationalId = dto.NationalId,
            DateOfBirth = dto.DateOfBirth,
            EmergencyContactName = dto.EmergencyContactName,
            EmergencyContactPhone = dto.EmergencyContactPhone,
            HouseId = dto.HouseId,
            IsActive = false,
            TenantStatus = TenantStatus.Inactive,
            HasCompletedInitialPayment = false,
            IsEmailVerified = false,
            TemporaryInitialPassword = dto.Password,
            LeaseStartMonth = leaseStartMonth,
            LeaseStartYear = leaseStartYear,
            SourceExplorerInterestId = dto.SourceExplorerInterestId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        // Flip the source ExplorerInterest to Converted in the SAME SaveChangesAsync call that
        // creates the tenant row below — no window where a payment completing on this house could
        // race PaymentService's supersede-on-payment query against this explorer's own still-Pending
        // interest before it's flipped.
        if (dto.SourceExplorerInterestId.HasValue)
        {
            var sourceInterest = await _context.ExplorerInterests
                .FirstOrDefaultAsync(ei => ei.Id == dto.SourceExplorerInterestId.Value);
            if (sourceInterest != null)
                sourceInterest.Status = "Converted";
            else
                _logger.LogWarning("SourceExplorerInterestId {InterestId} provided for new tenant {Email} but no matching ExplorerInterest row was found", dto.SourceExplorerInterestId, ShmsBackend.Api.Common.LogMask.Email(dto.Email));
        }

        await _unitOfWork.Tenants.AddAsync(tenant);
        await _unitOfWork.SaveChangesAsync();

        var verificationToken = Guid.NewGuid().ToString("N");
        tenant.EmailVerificationToken = verificationToken;
        tenant.EmailVerificationTokenExpiry = DateTime.UtcNow.AddDays(14);
        await _unitOfWork.SaveChangesAsync();

        try
        {
            await _notificationService.SendToRolesAsync(
                new[]
                {
                    NotificationAudience.SuperAdmin,
                    NotificationAudience.Admin,
                    NotificationAudience.Secretary,
                    NotificationAudience.Manager,
                    NotificationAudience.Accountant
                },
                $"New tenant {tenant.FirstName} {tenant.LastName} has been registered.",
                "user"
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send notification for tenant creation {Email}", ShmsBackend.Api.Common.LogMask.Email(tenant.Email));
        }

        if (dto.HouseId.HasValue)
        {
            var house = await _context.Houses
                .Include(h => h.Flat)
                .FirstOrDefaultAsync(h => h.Id == dto.HouseId.Value);

            if (house != null && house.IsAwaitingExistingTenant)
            {
                tenant.HasCompletedInitialPayment = true;
                tenant.TenantStatus = TenantStatus.Pending;
                tenant.DepositAlreadySitting = dto.DepositAlreadySitting;
                tenant.ExternalDepositAmount = dto.ExternalDepositAmount;

                try
                {
                    await _context.TenantHouseHistories.AddAsync(new TenantHouseHistory
                    {
                        Id = Guid.NewGuid(),
                        HouseId = house.Id,
                        TenantId = tenant.Id,
                        TenantFirstName = tenant.FirstName,
                        TenantLastName = tenant.LastName,
                        TenantEmail = tenant.Email,
                        TenantPhone = tenant.PhoneNumber,
                        HouseNumber = house.HouseNumber,
                        FlatName = house.Flat?.FlatName ?? "",
                        AssignedAt = DateTime.UtcNow,
                        RemovedAt = null,
                        TenancyCycle = tenant.TenancyCycle
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to write TenantHouseHistory for existing tenant {TenantId}", tenant.Id);
                }

                string? verificationLink = null;
                var tempPassword = tenant.TemporaryInitialPassword;
                if (!string.IsNullOrEmpty(tenant.EmailVerificationToken) && !string.IsNullOrEmpty(tempPassword))
                {
                    verificationLink = _frontendUrlService.GetPortalEmailVerificationUrl(
                        tenant.EmailVerificationToken, tenant.Email, PortalUserType.Tenant);
                }

                // Combined account-ready email (login details + agreement-signing instructions) —
                // replaces the previous separate SendPortalVerifyWithPasswordEmailAsync +
                // SendAgreementForSigningAsync pair.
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
                        _logger.LogError(ex, "Failed to send account-ready email to existing tenant {Email} (attempt {Attempt}/3)", ShmsBackend.Api.Common.LogMask.Email(tenant.Email), attempt);
                        if (attempt < 3) await Task.Delay(2000);
                    }
                }
                if (emailSent && verificationLink != null) { tenant.VerificationEmailSentAt = DateTime.UtcNow; }

                house.OccupancyStatus = OccupancyStatus.Occupied;
                house.IsAwaitingExistingTenant = false;

                var paymentMonth = tenant.LeaseStartMonth ?? ShmsBackend.Api.Utilities.Eat.Now.Month;
                var paymentYear = tenant.LeaseStartYear ?? ShmsBackend.Api.Utilities.Eat.Now.Year;

                // Honor a rent change scheduled to take effect on or before this tenant's actual
                // move-in month — same "pick the latest change that's already due by then" logic as
                // PaymentService.CreateInitialPaymentAsync.
                var applicableRentChange = await _context.PendingRentChanges
                    .Where(pc => pc.HouseId == house.Id && pc.AppliedAt == null
                        && (pc.EffectiveYear < paymentYear || (pc.EffectiveYear == paymentYear && pc.EffectiveMonth <= paymentMonth)))
                    .OrderByDescending(pc => pc.EffectiveYear)
                    .ThenByDescending(pc => pc.EffectiveMonth)
                    .FirstOrDefaultAsync();
                var effectiveRentFee = applicableRentChange?.NewRentFee ?? house.RentFee;

                var rentDueDay = house.Flat != null
                    ? Math.Min(house.Flat.RentDueDay, DateTime.DaysInMonth(paymentYear, paymentMonth))
                    : DateTime.DaysInMonth(paymentYear, paymentMonth);
                var dueDate = new DateTime(paymentYear, paymentMonth, rentDueDay);
                var monthName = new DateTime(paymentYear, paymentMonth, 1).ToString("MMMM yyyy");

                await _context.Payments.AddAsync(new ShmsBackend.Data.Models.Entities.Portal.Payment
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.Id,
                    HouseId = house.Id,
                    FlatId = house.FlatId,
                    LandlordId = house.Flat?.LandlordId,
                    Amount = effectiveRentFee,
                    AmountPaid = 0,
                    Balance = effectiveRentFee,
                    RentAmount = effectiveRentFee,
                    ServiceChargeAmount = 0m,
                    Month = paymentMonth,
                    Year = paymentYear,
                    IsInitialPayment = false,
                    PaymentType = PaymentType.Rent,
                    PhoneNumber = tenant.PhoneNumber,
                    DueDate = dueDate,
                    PaymentStatus = PaymentTransactionStatus.Pending,
                    Description = $"Monthly rent - {monthName}",
                    TenancyCycle = tenant.TenancyCycle,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });

                await _context.SaveChangesAsync();
                await _cacheHelper.InvalidatePublicListingsCacheAsync();
            }
        }

        _logger.LogInformation("Tenant created: {Email}", ShmsBackend.Api.Common.LogMask.Email(tenant.Email));
        return tenant;
    }

    public async Task<Tenant?> GetByIdAsync(Guid id)
    {
        return await _unitOfWork.Tenants.GetByIdAsync(id);
    }

    public async Task<IEnumerable<Tenant>> GetAllAsync()
    {
        return await _context.Tenants
            .Include(t => t.House)
            .ThenInclude(h => h!.Flat)
            .Where(t => !t.IsDeleted)
            .ToListAsync();
    }

    public async Task<Tenant> UpdateAsync(Guid id, UpdateTenantDto dto)
    {
        var tenant = await _unitOfWork.Tenants.GetByIdAsync(id);
        if (tenant == null)
            throw new InvalidOperationException("Tenant not found");

        var oldHouseId = tenant.HouseId;

        if (!string.IsNullOrEmpty(dto.Email) && dto.Email.ToLower() != tenant.Email)
        {
            var duplicate = await _unitOfWork.Tenants.GetByEmailAsync(dto.Email);
            if (duplicate != null)
                throw new InvalidOperationException($"Email {dto.Email} is already in use");
            tenant.Email = dto.Email.ToLower().Trim();
        }

        if (!string.IsNullOrEmpty(dto.FirstName)) tenant.FirstName = dto.FirstName;
        if (!string.IsNullOrEmpty(dto.LastName)) tenant.LastName = dto.LastName;
        if (!string.IsNullOrEmpty(dto.PhoneNumber)) tenant.PhoneNumber = dto.PhoneNumber;
        if (dto.IsActive.HasValue) tenant.IsActive = dto.IsActive.Value;
        if (!string.IsNullOrEmpty(dto.NationalId)) tenant.NationalId = dto.NationalId;
        if (dto.DateOfBirth.HasValue) tenant.DateOfBirth = dto.DateOfBirth.Value;
        if (!string.IsNullOrEmpty(dto.EmergencyContactName)) tenant.EmergencyContactName = dto.EmergencyContactName;
        if (!string.IsNullOrEmpty(dto.EmergencyContactPhone)) tenant.EmergencyContactPhone = dto.EmergencyContactPhone;
        if (dto.HouseId.HasValue)
        {
            var houseTaken = await _context.Tenants.AnyAsync(t => t.HouseId == dto.HouseId && !t.IsDeleted && t.Id != tenant.Id && t.TenantStatus != TenantStatus.SettlingVacate);
            if (houseTaken)
                throw new InvalidOperationException("This house already has an active or pending tenant assigned to it.");
            tenant.HouseId = dto.HouseId.Value;
        }

        tenant.UpdatedAt = DateTime.UtcNow;
        await _unitOfWork.Tenants.UpdateAsync(tenant);
        await _unitOfWork.SaveChangesAsync();

        if (dto.HouseId.HasValue && dto.HouseId != oldHouseId)
        {
            try
            {
                var house = await _context.Houses
                    .Include(h => h.Flat)
                    .FirstOrDefaultAsync(h => h.Id == dto.HouseId.Value);

                if (house != null)
                {
                    await _notificationService.SendToUserAsync(
                        tenant.Id.ToString(),
                        $"You have been assigned to House {house.HouseNumber} in {house.Flat?.FlatName ?? ""}. Welcome!",
                        "housing");

                    if (house.Flat?.LandlordId != null)
                    {
                        await _notificationService.SendToUserAsync(
                            house.Flat.LandlordId.ToString(),
                            $"Tenant {tenant.FirstName} {tenant.LastName} has been assigned to House {house.HouseNumber} in {house.Flat.FlatName}.",
                            "housing");
                    }

                    await _notificationService.SendToRolesAsync(
                        new[]
                        {
                            NotificationAudience.SuperAdmin,
                            NotificationAudience.Admin,
                            NotificationAudience.Secretary,
                            NotificationAudience.Manager,
                            NotificationAudience.Accountant
                        },
                        $"Tenant {tenant.FirstName} {tenant.LastName} has been assigned to House {house.HouseNumber} in {house.Flat?.FlatName ?? ""}.",
                        "housing");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send house assignment notifications for tenant {Id}", tenant.Id);
            }
        }

        if (dto.HouseId.HasValue && dto.HouseId != oldHouseId)
        {
            try
            {
                if (oldHouseId.HasValue)
                {
                    var openHistory = await _context.TenantHouseHistories
                        .FirstOrDefaultAsync(h =>
                            h.TenantId == tenant.Id &&
                            h.HouseId == oldHouseId.Value &&
                            h.RemovedAt == null);
                    if (openHistory != null)
                    {
                        openHistory.RemovedAt = DateTime.UtcNow;
                        await _context.SaveChangesAsync();
                    }
                }

                var newHouse = await _context.Houses
                    .Include(h => h.Flat)
                    .FirstOrDefaultAsync(h => h.Id == dto.HouseId.Value);

                if (newHouse != null)
                {
                    var history = new TenantHouseHistory
                    {
                        Id = Guid.NewGuid(),
                        HouseId = newHouse.Id,
                        TenantId = tenant.Id,
                        TenantFirstName = tenant.FirstName,
                        TenantLastName = tenant.LastName,
                        TenantEmail = tenant.Email,
                        TenantPhone = tenant.PhoneNumber,
                        HouseNumber = newHouse.HouseNumber,
                        FlatName = newHouse.Flat?.FlatName ?? "",
                        AssignedAt = DateTime.UtcNow,
                        RemovedAt = null,
                        TenancyCycle = tenant.TenancyCycle
                    };
                    await _context.TenantHouseHistories.AddAsync(history);
                    await _context.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write TenantHouseHistory for tenant {TenantId}, house {HouseId}", tenant.Id, dto.HouseId);
            }
        }

        _logger.LogInformation("Tenant updated: {Id}", id);
        return tenant;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var tenant = await _context.Tenants
            .Include(t => t.House)
            .FirstOrDefaultAsync(t => t.Id == id);
        if (tenant == null) return false;

        if (!tenant.HasCompletedInitialPayment)
        {
            // An unpaid registration never changed the house's occupancy (that only happens on payment),
            // so the house is left exactly as it is — it may still be occupied by an outgoing tenant.
            // Soft-delete (not remove): initiated/failed payment attempts still reference this tenant.
            var ownHistory = await _context.TenantHouseHistories.Where(h => h.TenantId == id).ToListAsync();
            if (ownHistory.Count > 0)
                _context.TenantHouseHistories.RemoveRange(ownHistory);

            var unpaidRows = await _context.Payments.Where(p => p.TenantId == id && !p.IsDeleted).ToListAsync();
            foreach (var row in unpaidRows)
            {
                row.IsDeleted = true;
                row.UpdatedAt = DateTime.UtcNow;
            }

            // Explorer-converted registration being removed: the explorer's interest goes back to Pending
            // so management can convert them again (same as replace / 72h expiry).
            if (tenant.SourceExplorerInterestId.HasValue)
            {
                var interest = await _context.ExplorerInterests
                    .FirstOrDefaultAsync(ei => ei.Id == tenant.SourceExplorerInterestId.Value && ei.Status == "Converted");
                if (interest != null) interest.Status = "Pending";
            }

            tenant.IsDeleted = true;
            tenant.DeletedAt = DateTime.UtcNow;
            tenant.IsActive = false;
            await _sessions.EndAllAsync(tenant.Id, ShmsBackend.Api.Services.Auth.SessionKinds.Portal, ShmsBackend.Api.Services.Auth.SessionEndReasons.Deleted);
            await _context.SaveChangesAsync();
            await _cacheHelper.InvalidatePublicListingsCacheAsync();
            return true;
        }

        if (tenant.House != null)
        {
            var hasOtherActiveTenant = await _context.Tenants.AnyAsync(t =>
                t.Id != id
                && t.HouseId == tenant.House.Id
                && !t.IsDeleted
                && t.TenantStatus != TenantStatus.SettlingVacate);

            if (!hasOtherActiveTenant)
            {
                tenant.House.OccupancyStatus = OccupancyStatus.Vacant;
                tenant.House.PaymentStatus = PaymentStatus.NotPaid;
                tenant.House.UpdatedAt = DateTime.UtcNow;
            }
        }

        var openHistory = await _context.TenantHouseHistories
            .Where(h => h.TenantId == id && h.RemovedAt == null)
            .FirstOrDefaultAsync();
        if (openHistory != null)
            openHistory.RemovedAt = DateTime.UtcNow;

        tenant.IsDeleted = true;
        tenant.DeletedAt = DateTime.UtcNow;
        tenant.IsActive = false;
        tenant.PointsBalance = 0;
        await _sessions.EndAllAsync(tenant.Id, ShmsBackend.Api.Services.Auth.SessionKinds.Portal, ShmsBackend.Api.Services.Auth.SessionEndReasons.Deleted);

        await _unitOfWork.SaveChangesAsync();
        await _cacheHelper.InvalidatePublicListingsCacheAsync();

        _logger.LogInformation("Tenant deleted: {Id}", id);
        return true;
    }

    public async Task<bool> ToggleStatusAsync(Guid id)
    {
        var tenant = await _unitOfWork.Tenants.GetByIdAsync(id);
        if (tenant == null) return false;

        tenant.IsActive = !tenant.IsActive;
        tenant.UpdatedAt = DateTime.UtcNow;

        if (!tenant.IsActive)
        {
            // Signed out on every device. Re-activating later does not bring an old session back.
            await _sessions.EndAllAsync(tenant.Id, ShmsBackend.Api.Services.Auth.SessionKinds.Portal, ShmsBackend.Api.Services.Auth.SessionEndReasons.Deactivated);

            try
            {
                await _emailService.SendAccountDeactivatedEmailAsync(tenant.Email, tenant.FirstName, tenant.Id.ToString(), true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send deactivation email to {Email}", ShmsBackend.Api.Common.LogMask.Email(tenant.Email));
            }
        }
        else
        {
            try
            {
                await _emailService.SendAccountReactivatedEmailAsync(tenant.Email, tenant.FirstName, tenant.Id.ToString(), true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send reactivation email to {Email}", ShmsBackend.Api.Common.LogMask.Email(tenant.Email));
            }
        }

        try
        {
            await _notificationService.SendToUserAsync(
                tenant.Id.ToString(),
                tenant.IsActive
                    ? "Your account has been reactivated. You can now log in."
                    : "Your account has been deactivated. Please contact your administrator.",
                "account");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send status change notification for tenant {Id}", tenant.Id);
        }

        await _unitOfWork.Tenants.UpdateAsync(tenant);
        await _unitOfWork.SaveChangesAsync();

        _logger.LogInformation("Tenant status toggled: {Id}, IsActive: {IsActive}", id, tenant.IsActive);
        return true;
    }

    private async Task WriteHouseHistoryAsync(Tenant tenant, Guid houseId)
    {
        var house = await _context.Houses
            .Include(h => h.Flat)
            .FirstOrDefaultAsync(h => h.Id == houseId);

        if (house != null)
        {
            var history = new TenantHouseHistory
            {
                Id = Guid.NewGuid(),
                HouseId = house.Id,
                TenantId = tenant.Id,
                TenantFirstName = tenant.FirstName,
                TenantLastName = tenant.LastName,
                TenantEmail = tenant.Email,
                TenantPhone = tenant.PhoneNumber,
                HouseNumber = house.HouseNumber,
                FlatName = house.Flat?.FlatName ?? "",
                AssignedAt = DateTime.UtcNow,
                RemovedAt = null,
                TenancyCycle = tenant.TenancyCycle
            };
            await _context.TenantHouseHistories.AddAsync(history);
            await _context.SaveChangesAsync();
        }
    }
}
