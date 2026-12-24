namespace ShmsBackend.Api.Services.Reports;

/// <summary>
/// How much of a rent month was paid with points, for its receipt. M-Pesa money is recorded per receipt
/// (PaymentApplications) and credit carried from an earlier overpayment is on the row (CreditApplied); a redemption
/// writes neither, so whatever else the month has been paid came from points. Only for a month a redemption touched.
/// </summary>
public static class ReceiptSplit
{
    public static decimal PointsPart(decimal amountPaid, decimal mpesaApplied, decimal? creditApplied, string? redemptionReference)
    {
        if (string.IsNullOrWhiteSpace(redemptionReference)) return 0m;
        var points = amountPaid - mpesaApplied - (creditApplied ?? 0m);
        return points > 0 ? points : 0m;
    }
}
