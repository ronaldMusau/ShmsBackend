using System.ComponentModel.DataAnnotations;

namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Money in SHMS is whole shillings only (Ronald, 24 Dec 2026): no cents, at least KES 1.
/// M-Pesa only takes whole shillings, so an amount with cents could never be paid exactly.
/// Empty (null) passes; use [Required] where the amount must be given. Set AllowZero where 0 is a real choice
/// (a damage line with no damage, a band with no charge).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class WholeShillingsAttribute : ValidationAttribute
{
    public bool AllowZero { get; init; }

    public WholeShillingsAttribute()
        : base("{0} must be a whole number of shillings (no cents).") { }

    public override bool IsValid(object? value)
    {
        if (value is null) return true;
        if (value is not decimal d) return false;
        if (d == 0) return AllowZero;
        return d >= 1 && decimal.Truncate(d) == d;
    }

    public override string FormatErrorMessage(string name) =>
        AllowZero
            ? $"{name} must be a whole number of shillings (no cents)."
            : $"{name} must be a whole number of shillings, KES 1 or more (no cents).";

    public static bool IsWhole(decimal amount) => amount >= 1 && decimal.Truncate(amount) == amount;
}
