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
/// A month paid partly with points and partly by M-Pesa (25 Dec 2026, QA-1 January: KES 1 points, then KES 1 by M-Pesa).
/// The points part is recorded on the month, so the M-Pesa part can be checked and reversed without touching the points,
/// and the month stays an M-Pesa month once M-Pesa money is on it.
/// </summary>
public class MixedPointsMpesaMonthTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid HouseId = Guid.NewGuid();

    private static ShmsDbContext Db(string name)
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(name).Options);

    private static PaymentDistributionService Service(ShmsDbContext db)
        => new(db, Mock.Of<ICacheHelper>(), new VacateOwedCalculator(db), NullLogger<PaymentDistributionService>.Instance);

    private static void Seed(ShmsDbContext db, decimal amount, decimal paid, PaymentMethod method, string? receipt)
    {
        var flatId = Guid.NewGuid();
        db.Flats.Add(new Flat { Id = flatId, FlatName = "Test flats", LandlordId = Guid.NewGuid(), RewardEnabled = true });
        db.Houses.Add(new House { Id = HouseId, HouseNumber = "T1", RentFee = amount, FlatId = flatId });
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(), TenantId = TenantId, HouseId = HouseId, FlatId = flatId, TenancyCycle = 1,
            Month = 9, Year = 2027, Amount = amount, AmountPaid = paid, Balance = amount - paid,
            PaymentStatus = paid > 0 ? PaymentTransactionStatus.PartiallyPaid : PaymentTransactionStatus.Pending,
            PaymentType = PaymentType.Rent, PaymentMethod = method, MpesaReceiptNumber = receipt, DueDate = new DateTime(2027, 9, 6)
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Points_on_an_unpaid_month_are_recorded_and_mark_it_as_paid_by_points()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 10m, 0m, PaymentMethod.Mpesa, null);
        using (var db = Db(name)) await Service(db).DistributePaymentAsync(TenantId, HouseId, 1m, 1, redemptionReference: "RDM-1");

        using var check = Db(name);
        var row = await check.Payments.SingleAsync();
        row.PointsApplied.Should().Be(1m);
        row.PaymentMethod.Should().Be(PaymentMethod.PointsRedemption);
    }

    [Fact]
    public async Task Points_on_a_month_already_paid_by_mpesa_keep_it_an_mpesa_month()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 10m, 4m, PaymentMethod.Mpesa, "RCPT000001");
        using (var db = Db(name)) await Service(db).DistributePaymentAsync(TenantId, HouseId, 1m, 1, redemptionReference: "RDM-1");

        using var check = Db(name);
        var row = await check.Payments.SingleAsync();
        row.PointsApplied.Should().Be(1m);
        row.AmountPaid.Should().Be(5m);
        row.PaymentMethod.Should().Be(PaymentMethod.Mpesa);
    }

    [Fact]
    public async Task Mpesa_money_on_a_points_month_makes_it_an_mpesa_month_with_an_application()
    {
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 10m, 0m, PaymentMethod.Mpesa, null);
        using (var db = Db(name)) await Service(db).DistributePaymentAsync(TenantId, HouseId, 1m, 1, redemptionReference: "RDM-1");
        using (var db = Db(name)) await Service(db).DistributePaymentAsync(TenantId, HouseId, 2m, 1, "RCPT000002", "ws_CO_TEST");

        using var check = Db(name);
        var row = await check.Payments.Include(p => p.Applications).SingleAsync();
        row.AmountPaid.Should().Be(3m);
        row.PointsApplied.Should().Be(1m);
        row.PaymentMethod.Should().Be(PaymentMethod.Mpesa);
        row.Applications.Sum(a => a.AmountApplied).Should().Be(2m);
        ReconciliationScanner.Explained(2m, row.CreditApplied, row.PointsApplied).Should().Be(row.AmountPaid);
    }

    [Fact]
    public async Task Money_recorded_before_its_receipt_still_gets_an_application_for_its_prompt()
    {
        // automatic recording (M-Pesa confirmed twice, receipt to follow): no receipt number, only the prompt id
        var name = Guid.NewGuid().ToString();
        using (var db = Db(name)) Seed(db, 10m, 0m, PaymentMethod.Mpesa, null);
        using (var db = Db(name)) await Service(db).DistributePaymentAsync(TenantId, HouseId, 3m, 1, null, "ws_CO_AUTO");

        using var check = Db(name);
        var app = await check.PaymentApplications.SingleAsync();
        app.CheckoutRequestId.Should().Be("ws_CO_AUTO");
        app.MpesaReceiptNumber.Should().BeEmpty(); // the late receipt is attached to it when it arrives
        app.AmountApplied.Should().Be(3m);
    }

    [Fact]
    public void Reversing_the_mpesa_part_keeps_the_points_and_credit()
    {
        // KES 1 points + KES 2 credit stay; the M-Pesa receipt being reversed comes off
        ReversalService.KeptOnTarget(creditApplied: 2m, pointsApplied: 1m, remainingReceipts: 0m).Should().Be(3m);
        ReversalService.KeptOnTarget(null, null, 4m).Should().Be(4m);
    }

    [Fact]
    public void A_mixed_month_whose_mpesa_part_does_not_add_up_is_caught()
    {
        // paid 5 = points 1 + receipts 2 leaves 2 unexplained
        ReconciliationScanner.Explained(2m, null, 1m).Should().NotBe(5m);
    }
}
