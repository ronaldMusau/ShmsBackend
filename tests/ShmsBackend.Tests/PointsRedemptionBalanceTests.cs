using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// Live test 19 Dec 2026: redeeming 1 point (KES 0.01) on a part-paid month left AmountPaid 1.01 but Balance 1.00 in the
/// database. These pin down what the distribution itself writes, so a wrong balance can be traced to its real cause.
/// </summary>
public class PointsRedemptionBalanceTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid HouseId = Guid.NewGuid();

    private static ShmsDbContext Db(string name)
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(name).Options);

    private static PaymentDistributionService Service(ShmsDbContext db)
        => new(db, Mock.Of<ICacheHelper>(), new VacateOwedCalculator(db), NullLogger<PaymentDistributionService>.Instance);

    private static void Seed(ShmsDbContext db, decimal amount, decimal paid)
    {
        // The distribution loads the house together with its flat (an inner join), so the house needs one.
        var flatId = Guid.NewGuid();
        db.Flats.Add(new Flat { Id = flatId, FlatName = "Test flats", LandlordId = Guid.NewGuid(), RewardEnabled = true });
        db.Houses.Add(new House { Id = HouseId, HouseNumber = "T1", RentFee = amount, FlatId = flatId });
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(), TenantId = TenantId, HouseId = HouseId, FlatId = flatId, TenancyCycle = 1,
            Month = 9, Year = 2027, Amount = amount, AmountPaid = paid, Balance = amount - paid,
            PaymentStatus = PaymentTransactionStatus.PartiallyPaid, PaymentType = PaymentType.Rent,
            PaymentMethod = PaymentMethod.Mpesa, MpesaReceiptNumber = "TESTRCPT", DueDate = new DateTime(2027, 9, 6)
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task One_cent_of_points_on_a_part_paid_month_leaves_the_right_balance()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 2m, 1m);

        using (var db = Db(name))
            await Service(db).DistributePaymentAsync(TenantId, HouseId, 1m * 0.0100m, 1, redemptionReference: "RDM-TEST");

        using var check = Db(name);
        var row = await check.Payments.SingleAsync();
        row.AmountPaid.Should().Be(1.01m);
        row.Balance.Should().Be(0.99m);
        row.PaymentStatus.Should().Be(PaymentTransactionStatus.PartiallyPaid);
    }

    [Fact]
    public async Task Paid_plus_balance_always_equals_the_amount_after_a_redemption()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 2m, 1m);

        using (var db = Db(name))
            await Service(db).DistributePaymentAsync(TenantId, HouseId, 0.25m, 1, redemptionReference: "RDM-TEST");

        using var check = Db(name);
        var row = await check.Payments.SingleAsync();
        (row.AmountPaid + row.Balance).Should().Be(row.Amount);
    }

    [Fact]
    public async Task Half_a_cent_is_refused_and_nothing_changes()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 2m, 1m);

        using (var db = Db(name))
        {
            var act = () => Service(db).DistributePaymentAsync(TenantId, HouseId, 0.005m, 1, redemptionReference: "RDM-TEST");
            await act.Should().ThrowAsync<ArgumentException>();
        }

        using var check = Db(name);
        var row = await check.Payments.SingleAsync();
        row.AmountPaid.Should().Be(1m);
        row.Balance.Should().Be(1m);
    }

    // Rule (24 Dec 2026): whole shillings only. Points worth less than KES 1 are not redeemed; the part of the points
    // that doesn't make a whole shilling stays on the balance.
    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(1.01, 1, 1, 1)]          // the 0.01 point stays
    [InlineData(4.2, 1, 4, 4)]           // BS5's balance: KES 4, 0.2 points stay
    [InlineData(0.99, 1, 0, 0)]          // worth less than KES 1: nothing redeemed
    [InlineData(1, 0.005, 0, 0)]
    [InlineData(250, 0.005, 1, 200)]     // 250 points at half a cent = KES 1.25 -> KES 1 for 200 points, 50 stay
    [InlineData(10, 0.3, 3, 10)]
    [InlineData(7, 0.3, 2, 6.6667)]      // 2 / 0.3 = 6.666.. points, taken rounded UP to 4 decimals
    public void Points_turn_into_whole_shillings_and_only_the_points_worth_them_are_taken(decimal points, decimal rate, decimal kes, decimal used)
    {
        var r = RedemptionMath.Convert(points, rate);
        r.Kes.Should().Be(kes);
        r.PointsUsed.Should().Be(used);
        r.PointsUsed.Should().BeLessThanOrEqualTo(points);
        RedemptionMath.IsWholeShillings(r.Kes).Should().BeTrue();
        if (kes > 0) (r.PointsUsed * rate).Should().BeGreaterThanOrEqualTo(kes);   // never more money than the points taken are worth
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(0.005, 200)]
    [InlineData(0.3, 3.3334)]
    public void Minimum_points_are_worth_one_shilling(decimal rate, decimal min)
        => RedemptionMath.MinimumPoints(rate).Should().Be(min);

    // The receipt of a month paid partly by points shows the points part.
    [Theory]
    [InlineData(2, 1, null, "RDM-1", 1)]     // KES 1 by M-Pesa + KES 1 by points
    [InlineData(2, 0, null, "RDM-1", 2)]     // all by points
    [InlineData(3, 1, 1.0, "RDM-1", 1)]      // credit carried in is not points
    [InlineData(2, 2, null, null, 0)]        // no redemption on this month
    [InlineData(1, 2, null, "RDM-1", 0)]     // never negative
    public void Receipt_shows_the_points_part_of_a_month(decimal amountPaid, decimal mpesa, double? credit, string? reference, decimal points)
        => ShmsBackend.Api.Services.Reports.ReceiptSplit.PointsPart(amountPaid, mpesa, (decimal?)credit, reference).Should().Be(points);
}
