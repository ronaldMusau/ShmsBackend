namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// The money a successful rent prompt brings in, worked out from what WE asked for, not from the callback alone.
/// M-Pesa's status check only says paid or not paid, so a callback's Amount is never trusted on its own:
///  - paid = the amount prompted (stored on the attempt), or the callback's amount if smaller; older prompts that did not
///    store an amount fall back to the callback's amount;
///  - net = paid minus the service charge;
///  - applied to this row = net, up to what the row still owes;
///  - overpayment = money received in THIS transaction beyond this row (never more than the transaction's own rent),
///    which goes to the following months.
/// </summary>
public static class RentCallbackAmounts
{
    public record Result(decimal Paid, decimal NetCollected, decimal AppliedToRow, decimal Overpayment, bool Mismatch);

    public static Result Compute(decimal? requestedTotal, decimal callbackAmount, decimal serviceCharge,
        decimal rowAmount, decimal priorPaid, decimal? requestedDistribution)
    {
        var paid = requestedTotal.HasValue ? Math.Min(requestedTotal.Value, callbackAmount) : callbackAmount;
        var mismatch = requestedTotal.HasValue && requestedTotal.Value != callbackAmount;
        var net = Math.Max(0m, paid - serviceCharge);
        var capacity = Math.Max(0m, rowAmount - priorPaid);
        var applied = Math.Min(net, capacity);
        // The rent this transaction carries: the lump sum / advance asked for, but never more than was really received.
        var forThisTransaction = requestedDistribution.HasValue ? Math.Min(requestedDistribution.Value, net) : net;
        var overpayment = Math.Max(0m, forThisTransaction - applied);
        return new Result(paid, net, applied, overpayment, mismatch);
    }
}
