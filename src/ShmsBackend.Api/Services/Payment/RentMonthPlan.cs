namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Which monthly rent rows a tenant is missing. The scheduler used to create only the current month, so a month
/// in which the API was off on the 1st (TEST-A's November 2026) was never charged and could never become overdue.
/// Rules, all of which are tested:
///  - from the later of the lease start and the tenant's first row on their current house, up to this month;
///  - never more than <see cref="MaxMonthsBack"/> months back;
///  - never a month that already has a row, never before the lease starts;
///  - never after the vacate month, and none of the last N months when the deposit sits in for them.
/// </summary>
public static class RentMonthPlan
{
    public const int MaxMonthsBack = 12;

    public readonly record struct YearMonth(int Year, int Month)
    {
        public int Index => Year * 12 + (Month - 1);
        public static YearMonth FromIndex(int i) => new(i / 12, i % 12 + 1);
        public override string ToString() => new DateTime(Year, Month, 1).ToString("MMMM yyyy");
    }

    public static IReadOnlyList<YearMonth> MonthsToCreate(
        YearMonth now,
        YearMonth? leaseStart,
        YearMonth? firstRowOnHouse,
        IEnumerable<YearMonth> existing,
        YearMonth? vacateMonth,
        bool sitDepositForVacateMonth)
        => MonthsToCreate(now, leaseStart, firstRowOnHouse, existing, vacateMonth, sitDepositForVacateMonth ? 1 : 0);

    /// <summary>As above, with the number of months the deposit covers, ending with the vacate month (2 Jan 2027).</summary>
    public static IReadOnlyList<YearMonth> MonthsToCreate(
        YearMonth now,
        YearMonth? leaseStart,
        YearMonth? firstRowOnHouse,
        IEnumerable<YearMonth> existing,
        YearMonth? vacateMonth,
        int depositMonthsCovered)
    {
        // With no row on the current house yet there is nothing to measure from: only this month, as before.
        var startIndex = firstRowOnHouse?.Index ?? now.Index;
        if (leaseStart is { } ls && ls.Index > startIndex) startIndex = ls.Index;
        startIndex = Math.Max(startIndex, now.Index - MaxMonthsBack);

        var have = new HashSet<int>(existing.Select(e => e.Index));
        var result = new List<YearMonth>();
        for (var i = startIndex; i <= now.Index; i++)
        {
            if (have.Contains(i)) continue;
            if (leaseStart is { } l && i < l.Index) continue;
            if (vacateMonth is { } v)
            {
                if (i > v.Index) continue;
                if (depositMonthsCovered > 0 && i > v.Index - depositMonthsCovered) continue;
            }
            result.Add(YearMonth.FromIndex(i));
        }
        return result;
    }
}
