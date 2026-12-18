using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// F2 (M-Pesa fraud review): a rent callback's Amount is never trusted on its own. The amount applied is the amount we
/// prompted, or the callback's if smaller; and only money really received in the transaction goes to later months.
/// </summary>
public class RentCallbackAmountsTests
{
    [Fact]
    public void A_normal_payment_applies_what_was_prompted()
    {
        // KES 1 rent + KES 2 service charge prompted; the callback agrees.
        var r = RentCallbackAmounts.Compute(3m, 3m, 2m, rowAmount: 2m, priorPaid: 1m, requestedDistribution: null);
        r.Paid.Should().Be(3m);
        r.NetCollected.Should().Be(1m);
        r.AppliedToRow.Should().Be(1m);
        r.Overpayment.Should().Be(0m);
        r.Mismatch.Should().BeFalse();
    }

    [Fact]
    public void A_forged_bigger_amount_on_a_small_prompt_applies_only_what_was_prompted()
    {
        // A real KES 3 prompt, but the callback claims KES 20,002 to mark a KES 20,000 month paid.
        var r = RentCallbackAmounts.Compute(3m, 20_002m, 2m, rowAmount: 20_000m, priorPaid: 0m, requestedDistribution: null);
        r.Paid.Should().Be(3m);
        r.AppliedToRow.Should().Be(1m, "the month is not marked fully paid");
        r.Overpayment.Should().Be(0m);
        r.Mismatch.Should().BeTrue("the accountants are alerted");
    }

    [Fact]
    public void A_smaller_callback_amount_is_used_as_is()
    {
        var r = RentCallbackAmounts.Compute(102m, 52m, 2m, rowAmount: 100m, priorPaid: 0m, requestedDistribution: null);
        r.Paid.Should().Be(52m);
        r.AppliedToRow.Should().Be(50m);
        r.Mismatch.Should().BeTrue();
    }

    [Fact]
    public void Older_prompts_without_a_stored_amount_fall_back_to_the_callback()
    {
        var r = RentCallbackAmounts.Compute(null, 12m, 2m, rowAmount: 10m, priorPaid: 0m, requestedDistribution: null);
        r.Paid.Should().Be(12m);
        r.AppliedToRow.Should().Be(10m);
        r.Mismatch.Should().BeFalse();
    }

    [Fact]
    public void Paying_the_balance_of_a_part_paid_month_sends_nothing_to_later_months()
    {
        // Rent 2,000, 1,000 already paid; the balance 1,000 + 30 charge is prompted with no advance amount.
        // Before this fix the cumulative AmountPaid (2,000) was used, crediting a phantom 1,000 to next month.
        var r = RentCallbackAmounts.Compute(1_030m, 1_030m, 30m, rowAmount: 2_000m, priorPaid: 1_000m, requestedDistribution: null);
        r.AppliedToRow.Should().Be(1_000m);
        r.Overpayment.Should().Be(0m);
    }

    [Fact]
    public void An_advance_payment_spreads_only_the_rent_received()
    {
        // Pay ahead 5,000 on a 2,000 month with nothing paid yet: 2,000 here, 3,000 to the next months.
        var r = RentCallbackAmounts.Compute(5_050m, 5_050m, 50m, rowAmount: 2_000m, priorPaid: 0m, requestedDistribution: 5_000m);
        r.AppliedToRow.Should().Be(2_000m);
        r.Overpayment.Should().Be(3_000m);
    }

    [Fact]
    public void An_advance_on_a_part_paid_month_spreads_only_this_transactions_money()
    {
        // 1,000 of 2,000 already paid; a 3,000 lump sum: 1,000 closes this month, 2,000 goes on.
        var r = RentCallbackAmounts.Compute(3_050m, 3_050m, 50m, rowAmount: 2_000m, priorPaid: 1_000m, requestedDistribution: 3_000m);
        r.AppliedToRow.Should().Be(1_000m);
        r.Overpayment.Should().Be(2_000m);
    }

    [Fact]
    public void An_advance_never_spreads_more_than_was_received()
    {
        // The lump sum asked was 5,000, but only 1,050 arrived (smaller callback): nothing phantom goes on.
        var r = RentCallbackAmounts.Compute(5_050m, 1_050m, 50m, rowAmount: 2_000m, priorPaid: 0m, requestedDistribution: 5_000m);
        r.AppliedToRow.Should().Be(1_000m);
        r.Overpayment.Should().Be(0m);
    }
}
