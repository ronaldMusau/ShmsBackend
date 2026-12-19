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

    // The live case: 1 point at KES 0.005 a point is worth less than a cent, so nothing is redeemed.
    [Theory]
    [InlineData(1, 0.005, 0, 0)]
    [InlineData(2, 0.005, 0.01, 2)]
    [InlineData(3, 0.005, 0.01, 2)]      // the 3rd point is worth half a cent: it stays on the balance
    [InlineData(5, 0.01, 0.05, 5)]
    [InlineData(4.5, 0.01, 0.04, 4)]     // half a point is worth half a cent: it stays
    [InlineData(1, 0.003, 0, 0)]
    [InlineData(10, 0.003, 0.03, 10)]
    [InlineData(7, 0.003, 0.02, 6.6667)] // 0.02 / 0.003 = 6.6666.. points, taken rounded UP to 4 decimals
    public void Points_turn_into_whole_cents_and_only_the_points_worth_them_are_taken(decimal points, decimal rate, decimal kes, decimal used)
    {
        var r = RedemptionMath.Convert(points, rate);
        r.Kes.Should().Be(kes);
        r.PointsUsed.Should().Be(used);
        r.PointsUsed.Should().BeLessThanOrEqualTo(points);
        RedemptionMath.IsWholeCents(r.Kes).Should().BeTrue();
        if (kes > 0) (r.PointsUsed * rate).Should().BeGreaterThanOrEqualTo(kes);   // never more money than the points taken are worth
    }

    [Theory]
    [InlineData(0.005, 2)]
    [InlineData(0.01, 1)]
    [InlineData(0.003, 3.3334)]
    public void Minimum_points_are_worth_one_cent(decimal rate, decimal min)
        => RedemptionMath.MinimumPoints(rate).Should().Be(min);
}
