using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Reward;

public class RewardService : IRewardService
{
    private readonly ShmsDbContext _context;
    private readonly IPaymentDistributionService _distributionService;
    private readonly VacateOwedCalculator _vacateOwedCalculator;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<RewardService> _logger;

    public RewardService(
        ShmsDbContext context,
        IPaymentDistributionService distributionService,
        VacateOwedCalculator vacateOwedCalculator,
        IEmailService emailService,
        INotificationService notificationService,
        ILogger<RewardService> logger)
    {
        _context = context;
        _distributionService = distributionService;
        _vacateOwedCalculator = vacateOwedCalculator;
        _emailService = emailService;
        _notificationService = notificationService;
        _logger = logger;
    }

    public async Task<(decimal Points, decimal NewBalance)?> EarnPointsAsync(Guid tenantId, Guid houseId, decimal amountReceived, bool isInitialPayment, Guid relatedPaymentId)
    {
        var house = await _context.Houses.Include(h => h.Flat).FirstOrDefaultAsync(h => h.Id == houseId);
        if (house?.Flat == null || !house.Flat.RewardEnabled) return null;

        var settings = await _context.RewardSettings.FirstOrDefaultAsync();
        if (settings == null || !settings.IsGlobalEnabled) return null;

        var rate = isInitialPayment ? settings.InitialPaymentEarnRate : settings.RegularPaymentEarnRate;
        var points = amountReceived * rate;
        if (points <= 0) return null;

        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant == null) return null;

        // Add in the database (not to a copy in memory that is saved whole later), so a redemption happening at the
        // same moment is never overwritten. In a transaction with the history row unless the caller already has one.
        await using var ownTx = _context.Database.CurrentTransaction == null ? await _context.Database.BeginTransactionAsync() : null;
        await _context.Tenants.Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PointsBalance, t => t.PointsBalance + points));
        var balanceAfter = await _context.Tenants.Where(t => t.Id == tenantId).Select(t => t.PointsBalance).FirstAsync();
        _context.Entry(tenant).Property(t => t.PointsBalance).CurrentValue = balanceAfter;
        _context.Entry(tenant).Property(t => t.PointsBalance).OriginalValue = balanceAfter;

        _context.RewardTransactions.Add(new RewardTransaction
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            TransactionType = "Earned",
            Source = isInitialPayment ? "InitialPayment" : "RegularPayment",
            Points = points,
            AmountPaidOrRedeemed = amountReceived,
            BalanceAfter = balanceAfter,
            TenancyCycle = tenant.TenancyCycle,
            RelatedPaymentId = relatedPaymentId,
            CreatedAt = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();
        if (ownTx != null) await ownTx.CommitAsync();

        // The points-earned EMAIL is no longer sent from here — the caller (PaymentService.ProcessCallbackAsync)
        // folds it into the combined payment-confirmation email instead. The in-app notification stays here.
        try
        {
            await _notificationService.SendForcedToUserAsync(tenant.Id.ToString(),
                $"You earned {points:0.##} points! Your new balance is {tenant.PointsBalance:0.##} points.", "rewards", "PointsEarned", relatedPaymentId.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send points-earned notification to tenant {TenantId}", tenantId);
        }

        return (points, tenant.PointsBalance);
    }

    public async Task<RedeemPointsResult> RedeemPointsAsync(Guid tenantId, decimal pointsToRedeem)
    {
        // One redemption at a time per tenant (the same lock payment start-up uses). Without it, two taps at the same
        // moment both passed the balance check, both paid rent, and the balance went down only once.
        using var tenantLock = await ShmsBackend.Api.Helpers.TenantPaymentLock.AcquireAsync(tenantId);

        var tenant = await _context.Tenants
            .Include(t => t.House)
                .ThenInclude(h => h!.Flat)
            .FirstOrDefaultAsync(t => t.Id == tenantId);

        if (tenant == null || tenant.House == null)
            return new RedeemPointsResult { Success = false, Message = "No house assigned." };

        var settings = await _context.RewardSettings.FirstOrDefaultAsync();
        if (settings == null || !settings.IsGlobalEnabled || tenant.House.Flat == null || !tenant.House.Flat.RewardEnabled)
            return new RedeemPointsResult { Success = false, Message = "Rewards redemption is currently unavailable for this property." };

        if (pointsToRedeem <= 0 || pointsToRedeem > tenant.PointsBalance)
            return new RedeemPointsResult { Success = false, Message = "Insufficient points." };

        var kesAmount = pointsToRedeem * settings.RedemptionRate;
        if (kesAmount <= 0)
            return new RedeemPointsResult { Success = false, Message = "Insufficient points." };

        // Same cap as cash payments: with an approved vacate, redeem at most what's still owed through the
        // vacate month, so points never fill months after it.
        var activeVacate = await _vacateOwedCalculator.GetActiveApprovedVacateRequestAsync(tenantId);
        if (activeVacate != null)
        {
            var owed = await _vacateOwedCalculator.GetOwedThroughMonthAsync(
                tenantId, activeVacate.HouseId, activeVacate.TenancyCycle, activeVacate.VacateMonth, activeVacate.VacateYear);
            if (kesAmount > owed.Total)
                return new RedeemPointsResult
                {
                    Success = false,
                    Message = $"You can redeem up to KES {owed.Total:N2} before your vacate month — this redemption (KES {kesAmount:N2}) would exceed that."
                };
        }

        var redemptionReference = await GenerateRedemptionReferenceAsync();

        // Take the points in the database first, only if they are still there (safe even across servers), and pay
        // rent in the same transaction: if anything fails, the points come back and no rent is marked paid.
        await using var tx = await _context.Database.BeginTransactionAsync();
        var taken = await _context.Tenants
            .Where(t => t.Id == tenantId && t.PointsBalance >= pointsToRedeem)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PointsBalance, t => t.PointsBalance - pointsToRedeem));
        if (taken == 0)
        {
            await tx.RollbackAsync();
            return new RedeemPointsResult { Success = false, Message = "Insufficient points." };
        }
        var balanceAfter = await _context.Tenants.Where(t => t.Id == tenantId).Select(t => t.PointsBalance).FirstAsync();
        // The tracked copy must not write its old balance back over the one just taken.
        _context.Entry(tenant).Property(t => t.PointsBalance).CurrentValue = balanceAfter;
        _context.Entry(tenant).Property(t => t.PointsBalance).OriginalValue = balanceAfter;

        var itemized = await _distributionService.DistributePaymentAsync(
            tenantId, tenant.House.Id, kesAmount, tenant.TenancyCycle,
            redemptionReference: redemptionReference);

        Guid? relatedPaymentId = null;
        if (itemized.Count > 0)
        {
            var (month, year, _) = itemized[0];
            relatedPaymentId = await _context.Payments
                .Where(p => p.TenantId == tenantId && p.HouseId == tenant.House.Id
                         && p.Month == month && p.Year == year && !p.IsDeleted)
                .Select(p => (Guid?)p.Id)
                .FirstOrDefaultAsync();
        }

        _context.RewardTransactions.Add(new RewardTransaction
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            TransactionType = "Redeemed",
            Source = "Redemption",
            Points = pointsToRedeem,
            AmountPaidOrRedeemed = kesAmount,
            BalanceAfter = balanceAfter,
            TenancyCycle = tenant.TenancyCycle,
            RelatedPaymentId = relatedPaymentId,
            RedemptionReference = redemptionReference,
            CreatedAt = DateTime.UtcNow
        });

        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        try
        {
            await _emailService.SendPointsRedeemedEmailAsync(tenant.Email, tenant.FirstName, pointsToRedeem, kesAmount, redemptionReference, tenant.PointsBalance, tenant.Id.ToString(), true);
            await _notificationService.SendForcedToUserAsync(tenant.Id.ToString(),
                $"You redeemed {pointsToRedeem} points for KES {kesAmount:N2}. Reference: {redemptionReference}.", "rewards", "PointsRedeemed", redemptionReference);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send points-redeemed notification to tenant {TenantId}", tenantId);
        }

        return new RedeemPointsResult
        {
            Success = true,
            Message = "Points redeemed successfully.",
            RedemptionReference = redemptionReference,
            KesAmount = kesAmount,
            Itemized = itemized
        };
    }

    private async Task<string> GenerateRedemptionReferenceAsync()
    {
        var today = DateTime.UtcNow.Date;
        var countToday = await _context.RewardTransactions
            .CountAsync(t => t.Source == "Redemption" && t.CreatedAt >= today && t.CreatedAt < today.AddDays(1));
        var sequence = (countToday + 1).ToString("D6");
        return $"RDM-{today:yyyyMMdd}-{sequence}";
    }
}
