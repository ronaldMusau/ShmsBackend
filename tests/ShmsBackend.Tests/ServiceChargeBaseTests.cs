using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Tests;

/// <summary>
/// Every M-Pesa prompt carries the service charge for the amount it asks for. 25 Dec 2026: a KES 1 prompt on a month
/// that had been partly paid with points went out without its KES 2 charge, because a redemption on the row skipped it.
/// </summary>
public class ServiceChargeBaseTests
{
    [Fact]
    public void A_month_partly_paid_with_points_is_still_charged_on_the_typed_amount()
    {
        var month = new PaymentRecord { Amount = 10m, AmountPaid = 1m, Balance = 9m, RedemptionReference = "RDM-20261225-000001" };
        PaymentService.ServiceChargeBase(month, 1m).Should().Be(1m); // KES 1 typed: looked up in the KES 1-5 band
    }

    [Fact]
    public void Without_a_typed_amount_a_month_partly_paid_with_points_is_charged_on_what_it_still_owes()
    {
        var month = new PaymentRecord { Amount = 10m, AmountPaid = 1m, Balance = 9m, RedemptionReference = "RDM-20261225-000001" };
        PaymentService.ServiceChargeBase(month, null).Should().Be(9m);
    }

    [Theory]
    [InlineData(10, 4, 6, 3, 3)]     // typed amount wins
    [InlineData(10, 4, 6, null, 6)]  // else the balance
    [InlineData(10, 10, 0, null, 10)] // nothing owing (paying ahead on a paid row): the row amount
    public void The_charge_keys_on_the_prompted_amount(int amount, int paid, int balance, int? typed, int expected)
    {
        var month = new PaymentRecord { Amount = amount, AmountPaid = paid, Balance = balance };
        PaymentService.ServiceChargeBase(month, typed).Should().Be(expected);
    }
}
