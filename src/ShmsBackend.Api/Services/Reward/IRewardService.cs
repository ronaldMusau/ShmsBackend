namespace ShmsBackend.Api.Services.Reward;

public class RedeemPointsResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? RedemptionReference { get; set; }
    public decimal? KesAmount { get; set; }
    /// <summary>Points actually taken: only those worth whole cents (can be fewer than asked).</summary>
    public decimal? PointsUsed { get; set; }
    public List<(int month, int year, decimal applied)>? Itemized { get; set; }
}

public interface IRewardService
{
    Task<(decimal Points, decimal NewBalance)?> EarnPointsAsync(Guid tenantId, Guid houseId, decimal amountReceived, bool isInitialPayment, Guid relatedPaymentId);
    Task<RedeemPointsResult> RedeemPointsAsync(Guid tenantId, decimal pointsToRedeem);
}
