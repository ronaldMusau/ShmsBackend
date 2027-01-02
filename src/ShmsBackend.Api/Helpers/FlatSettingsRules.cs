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
        // 0 (left blank) = no grace period: tenants can be billed for complaints from their first month.
        if (billableGracePeriodMonths is < 0 or > 24) return "The billable grace period must be between 0 and 24 months (0 or blank means none).";
        if (vacateNoticeDeadlineDay is < 1 or > 28) return "The vacate notice deadline must be a day between 1 and 28.";
        return null;
    }

    /// <summary>Deposit months 0–12; a flat with no deposit (0) can't be a sitting flat (Ronald, 2 Jan 2027).
    /// Pass the values the flat will have after the change.</summary>
    public static string? DepositProblem(int depositMonths, bool sitDeposit)
    {
        if (depositMonths is < 0 or > 12) return "Deposit months must be between 0 and 12 (0 means no deposit).";
        if (depositMonths == 0 && sitDeposit) return "A flat with no deposit can't be a sitting flat. Set at least 1 deposit month, or turn sitting off.";
        return null;
    }
}
