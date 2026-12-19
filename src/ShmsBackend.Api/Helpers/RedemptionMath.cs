namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Turns points into money for a redemption. Money only ever moves in whole cents: the database keeps 2 decimals and
/// rounds anything finer separately per column, which on 19 Dec 2026 credited KES 0.005 of points as 0.01 paid while the
/// balance kept the extra cent. So the KES is rounded DOWN to whole cents, and only the points that buy exactly that much
/// are taken (the rest stay on the balance). Points keep 4 decimals, like the column.
/// </summary>
public static class RedemptionMath
{
    public const decimal Cent = 0.01m;

    /// <param name="pointsRequested">What the tenant asked to use.</param>
    /// <param name="rate">KES per point (RewardSettings.RedemptionRate).</param>
    /// <returns>Kes = whole cents to pay (0 when the points are worth less than a cent); PointsUsed = points to take, never more than asked.</returns>
    public static (decimal Kes, decimal PointsUsed) Convert(decimal pointsRequested, decimal rate)
    {
        if (pointsRequested <= 0 || rate <= 0) return (0m, 0m);
        var points = decimal.Round(pointsRequested, 4, MidpointRounding.ToZero);
        var kes = decimal.Round(points * rate, 2, MidpointRounding.ToZero);
        if (kes <= 0) return (0m, 0m);
        // The fewest points (to 4 decimals) that are worth this many cents. kes <= points * rate, so this is never more
        // than was asked; the Min is only a guard.
        var used = decimal.Round(kes / rate, 4, MidpointRounding.ToPositiveInfinity);
        return (kes, Math.Min(used, points));
    }

    /// <summary>The fewest points that are worth one cent at this rate (what the tenant needs to redeem at all).</summary>
    public static decimal MinimumPoints(decimal rate)
        => rate <= 0 ? 0m : decimal.Round(Cent / rate, 4, MidpointRounding.ToPositiveInfinity);

    public static bool IsWholeCents(decimal amount) => amount == decimal.Round(amount, 2);
}
