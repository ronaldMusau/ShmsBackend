namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// When a once-a-day job is due. It runs on or after its usual hour, as soon as the API is up, if it has not
/// already run today (UTC). The old rule only ran it inside a two-minute window, so an API that was off or
/// restarting at that moment skipped the whole day. The latest hour stops a job that sends messages from
/// firing late at night after a late restart; it then waits for the next morning.
/// Only for jobs that are safe to repeat (they act on what is still outstanding), so a second run on the
/// same day after a restart changes nothing.
/// </summary>
public static class DailyJobPlan
{
    public static bool IsDue(DateTime nowUtc, DateTime? lastRunUtc, int fromHourUtc, int untilHourUtc)
    {
        if (nowUtc.Hour < fromHourUtc || nowUtc.Hour >= untilHourUtc) return false;
        return lastRunUtc?.Date != nowUtc.Date;
    }
}
