namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Which moving-out months a tenant may pick (moving-out rebuild, Ronald, 2 Jan 2027). All of it is tested.
///  - The first month is this month (Nairobi time) while today is on or before the flat's notice deadline day,
///    otherwise next month.
///  - A sitting tenant with N deposit months uses the deposit up first (Ronald, 2 Jan 2027, 19:37): it covers the N
///    months after the first month, so the earliest moving-out month is the first month plus N. In January with two
///    deposit months the deposit covers February and March and the earliest month is March. Rent already paid for a
///    month the deposit covers is forfeited (after damages), as the warning shows.
///  - Six months are offered from the earliest one.
/// </summary>
public static class VacateMonthRules
{
    public const int MonthsOffered = 6;

    public static DateTime FirstMonth(DateTime nairobiNow, int deadlineDay)
    {
        var thisMonth = new DateTime(nairobiNow.Year, nairobiNow.Month, 1);
        return nairobiNow.Day <= deadlineDay ? thisMonth : thisMonth.AddMonths(1);
    }

    public static DateTime EarliestMonth(DateTime nairobiNow, int deadlineDay, int depositMonthsCovered)
        => FirstMonth(nairobiNow, deadlineDay).AddMonths(Math.Max(0, depositMonthsCovered));

    public static List<DateTime> AllowedMonths(DateTime nairobiNow, int deadlineDay, int depositMonthsCovered)
    {
        var earliest = EarliestMonth(nairobiNow, deadlineDay, depositMonthsCovered);
        return Enumerable.Range(0, MonthsOffered).Select(earliest.AddMonths).ToList();
    }

    /// <summary>
    /// How many months the deposit covers for a sitting tenant: the deposit they actually paid divided by the rent
    /// of their first month (whole months). Falls back to the flat's deposit months when there is no first
    /// payment to go by (a tenant brought in with the deposit already held). Not sitting = 0.
    /// </summary>
    public static int DepositMonthsCovered(bool sitDeposit, decimal? paidDeposit, decimal? firstMonthRent, int flatDepositMonths)
    {
        if (!sitDeposit) return 0;
        if (paidDeposit is > 0 && firstMonthRent is > 0)
            return Math.Max(1, (int)Math.Round(paidDeposit.Value / firstMonthRent.Value, MidpointRounding.AwayFromZero));
        return Math.Max(1, flatDepositMonths);
    }

    /// <summary>True when the month (year, month) is one the deposit covers for a notice ending at the moving-out month.</summary>
    public static bool IsDepositCovered(int year, int month, int vacateYear, int vacateMonth, int depositMonthsCovered)
    {
        if (depositMonthsCovered <= 0) return false;
        var i = year * 12 + month;
        var v = vacateYear * 12 + vacateMonth;
        return i <= v && i > v - depositMonthsCovered;
    }
}
