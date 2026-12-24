namespace ShmsBackend.Api.Utilities;

/// <summary>
/// East Africa Time (UTC+3, no daylight saving). All stored times are UTC; anything the server
/// writes into text itself (emails, notification wording, report headers) must go through here
/// so people read Nairobi time, not UTC. Screens do not need this: the API sends a "Z" marker
/// and the browser converts to the device's own time zone.
/// </summary>
public static class Eat
{
    public static DateTime From(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).AddHours(3);

    /// <summary>Nairobi wall-clock time now. Use for calendar rules (today's date, the day of the month, this month).</summary>
    public static DateTime Now => From(DateTime.UtcNow);

    /// <summary>Nairobi date today (midnight), to compare with stored calendar dates such as a rent due date.</summary>
    public static DateTime Today => Now.Date;
}
