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
            ? $"{Friendly(name)} must be a whole number of shillings (no cents)."
            : $"{Friendly(name)} must be a whole number of shillings, KES 1 or more (no cents).";

    /// <summary>A field name people can read: "RentFee" → "Rent", "BillableAmount" → "The amount" (the UI sweep found
    /// "RentFee must be…" on screen).</summary>
    public static string Friendly(string name)
    {
        var known = name switch
        {
            "RentFee" or "NewRentFee" => "Rent",
            "DepositFee" or "NewDepositFee" => "Deposit",
            "BillableAmount" or "Amount" or "AmountToPay" => "The amount",
            "ServiceCharge" or "ChargeAmount" => "The service charge",
            _ => null
        };
        if (known != null) return known;
        // Split PascalCase into words: "AssessedAmount" → "Assessed amount".
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c)) { sb.Append(' ').Append(char.ToLowerInvariant(c)); }
            else sb.Append(c);
        }
        return sb.Length == 0 ? "The amount" : sb.ToString();
    }

    public static bool IsWhole(decimal amount) => amount >= 1 && decimal.Truncate(amount) == amount;
}
