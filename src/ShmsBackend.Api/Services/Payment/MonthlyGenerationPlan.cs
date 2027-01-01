namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Decides when the scheduler must create the month's rent rows. The old rule ran only at 00:05 UTC on the
/// 1st, so an API that was off or restarting in that two-minute window never created the month. Now the
/// month is generated as soon as the API is up and it has not yet succeeded this month. The generation is
/// safe to repeat (it skips tenants who already have a row), so catching up can never double-charge anyone.
/// </summary>
public static class MonthlyGenerationPlan
{
    /// <summary>After a failed attempt, wait this long before trying again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);

    public static bool IsDue(DateTime nowUtc, DateTime? lastSuccessUtc, DateTime? lastAttemptUtc) // callers pass Nairobi time (Eat.Now) for all three
    {
        if (lastSuccessUtc is { } ok && ok.Year == nowUtc.Year && ok.Month == nowUtc.Month)
            return false;

        if (lastAttemptUtc is { } tried && nowUtc - tried < RetryAfter)
            return false;

        return true;
    }
}
