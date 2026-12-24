namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Turns points into money for a redemption. Rule (Ronald, 24 Dec 2026): a redemption is always a whole number of
/// shillings, never cents, whatever the rate in Settings. The KES is rounded DOWN to whole shillings, and only the points
/// that buy exactly that much are taken; the rest stay on the balance for later. Points keep 4 decimals, like the column.
/// (Before: whole cents, which let 1.01 KES of points pay a month and leave odd cents behind.)
/// </summary>
public static class RedemptionMath
{
    public const decimal Shilling = 1m;

    /// <param name="pointsRequested">What the tenant asked to use.</param>
    /// <param name="rate">KES per point (RewardSettings.RedemptionRate).</param>
    /// <returns>Kes = whole shillings to pay (0 when the points are worth less than KES 1); PointsUsed = points to take, never more than asked.</returns>
    public static (decimal Kes, decimal PointsUsed) Convert(decimal pointsRequested, decimal rate)
    {
        if (pointsRequested <= 0 || rate <= 0) return (0m, 0m);
        var points = decimal.Round(pointsRequested, 4, MidpointRounding.ToZero);
        var kes = decimal.Floor(points * rate);
        if (kes <= 0) return (0m, 0m);
        // The fewest points (to 4 decimals) that are worth this many shillings. kes <= points * rate, so this is never
        // more than was asked; the Min is only a guard.
        var used = decimal.Round(kes / rate, 4, MidpointRounding.ToPositiveInfinity);
        return (kes, Math.Min(used, points));
    }

    /// <summary>The fewest points that are worth KES 1 at this rate (what the tenant needs to redeem at all).</summary>
    public static decimal MinimumPoints(decimal rate)
        => rate <= 0 ? 0m : decimal.Round(Shilling / rate, 4, MidpointRounding.ToPositiveInfinity);

    /// <summary>Money is stored to the cent; anything finer is refused before it is saved.</summary>
    public static bool IsWholeCents(decimal amount) => amount == decimal.Round(amount, 2);

    public static bool IsWholeShillings(decimal amount) => amount == decimal.Floor(amount);
}
