using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShmsBackend.Api.Controllers;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// F1 (M-Pesa fraud review): a stored success callback is only a claim. Reconciliation applies it only after M-Pesa's own
/// status check says the prompt was paid, and never applies one that was rejected.
/// </summary>
public class ReconciliationHealerTests
{
    private const string Cid = "ws_CO_F1TEST";

    private static ShmsDbContext NewDb()
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static MpesaCallbackLog StoredSuccess(string? error = null) => new()
    {
        CheckoutRequestId = Cid,
        ResultCode = 0,
        ReceivedAt = DateTime.UtcNow.AddMinutes(-5),
        Error = error,
        RawJson = JsonSerializer.Serialize(new MpesaCallback
        {
            Body = new MpesaCallbackBody { stkCallback = new MpesaStkCallback { CheckoutRequestID = Cid, ResultCode = 0, ResultDesc = "forged" } }
        })
    };

    private static ReconciliationController.Issue StuckIssue()
        => new("StuckPrompt", "High", "Rent payment", Cid, 1m, "Stuck", DateTime.UtcNow.AddMinutes(-10), null, Cid, Key: "k1");

    private static (ReconciliationHealer healer, Mock<IPaymentService> payments) Healer(ShmsDbContext db, string statusCode)
    {
        var mpesa = new Mock<IMpesaService>();
        mpesa.Setup(m => m.QuerySTKStatusAsync(Cid)).ReturnsAsync(new STKQueryResponse { CheckoutRequestID = Cid, ResultCode = statusCode, ResultDesc = "desc" });
        mpesa.Setup(m => m.ExtractPaymentDetails(It.IsAny<MpesaCallback>())).Returns(new MpesaPaymentDetails());
        var payments = new Mock<IPaymentService>();
        return (new ReconciliationHealer(db, mpesa.Object, payments.Object, NullLogger<ReconciliationHealer>.Instance), payments);
    }

    [Theory]
    [InlineData("0", ReplayPlan.Replay)]
    [InlineData("", ReplayPlan.Wait)]
    [InlineData(null, ReplayPlan.Wait)]
    [InlineData("4999", ReplayPlan.Wait)]
    [InlineData("1032", ReplayPlan.Reject)]
    [InlineData("1037", ReplayPlan.Reject)]
    [InlineData("2001", ReplayPlan.Reject)]
    public void Only_a_paid_answer_from_MPesa_allows_a_replay(string? code, ReplayPlan expected)
        => CallbackLogMarks.ReplayPlanFor(code).Should().Be(expected);

    [Fact]
    public void Rejected_marks_are_recognised()
    {
        CallbackLogMarks.IsRejected(CallbackLogMarks.Rejected).Should().BeTrue();
        CallbackLogMarks.IsRejected("Recorded automatically after M-Pesa confirmed it was paid (receipt to follow)").Should().BeFalse();
        CallbackLogMarks.IsRejected(null).Should().BeFalse();
    }

    [Fact]
    public async Task A_forged_success_that_MPesa_says_was_not_paid_is_never_applied()
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(StoredSuccess());
        await db.SaveChangesAsync();
        var (healer, payments) = Healer(db, "1032");

        await healer.HealAsync(new[] { StuckIssue() });

        payments.Verify(p => p.ProcessCallbackAsync(It.IsAny<MpesaCallback>()), Times.Never);
        var log = await db.MpesaCallbackLogs.AsNoTracking().SingleAsync();
        log.Applied.Should().BeFalse();
        CallbackLogMarks.IsRejected(log.Error).Should().BeTrue("a rejected callback must never be picked up again");
    }

    [Fact]
    public async Task A_stored_success_is_applied_once_MPesa_says_it_was_paid()
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(StoredSuccess());
        await db.SaveChangesAsync();
        var (healer, payments) = Healer(db, "0");

        await healer.HealAsync(new[] { StuckIssue() });

        payments.Verify(p => p.ProcessCallbackAsync(It.IsAny<MpesaCallback>()), Times.Once);
    }

    [Fact]
    public async Task A_callback_rejected_on_arrival_is_never_replayed_even_if_the_prompt_was_paid()
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(StoredSuccess(CallbackLogMarks.Rejected));
        await db.SaveChangesAsync();
        var (healer, payments) = Healer(db, "0");

        await healer.HealAsync(new[] { StuckIssue() });

        payments.Verify(p => p.ProcessCallbackAsync(It.IsAny<MpesaCallback>()), Times.Never);
        healer.PaidAtMpesa.Should().ContainSingle("a paid prompt is recorded from our own stored amount instead, never from the rejected callback");
    }

    [Theory]
    [InlineData("")]
    [InlineData("4999")]
    public async Task With_no_definite_answer_the_stored_callback_waits(string code)
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(StoredSuccess());
        await db.SaveChangesAsync();
        var (healer, payments) = Healer(db, code);

        await healer.HealAsync(new[] { StuckIssue() });

        payments.Verify(p => p.ProcessCallbackAsync(It.IsAny<MpesaCallback>()), Times.Never);
        var log = await db.MpesaCallbackLogs.AsNoTracking().SingleAsync();
        log.Error.Should().BeNull("it is neither applied nor rejected until M-Pesa answers");
    }
}
