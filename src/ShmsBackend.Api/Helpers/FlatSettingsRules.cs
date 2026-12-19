namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Allowed values for a flat's rent and vacate settings, checked on the server for direct updates and edit requests
/// (the forms check the same ranges). A value that is not given is not checked: it means "leave it as it is".
/// </summary>
public static class FlatSettingsRules
{
    public static string? Problem(int? rentDueDay, int? billableGracePeriodMonths, int? vacateNoticeDeadlineDay)
    {
        if (rentDueDay is < 1 or > 28) return "Rent due day must be between 1 and 28.";
        if (billableGracePeriodMonths is < 1 or > 24) return "The billable grace period must be between 1 and 24 months.";
        if (vacateNoticeDeadlineDay is < 1 or > 28) return "The vacate notice deadline must be a day between 1 and 28.";
        return null;
    }
}
