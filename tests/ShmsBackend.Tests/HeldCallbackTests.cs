using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ShmsBackend.Api.Controllers;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// F3 (M-Pesa fraud review): a success callback that arrives while M-Pesa's own check cannot answer is held, never applied on
/// the secret alone. It is applied only after M-Pesa confirms, and its receipt (never its amount) is used when the payment is
/// recorded from our stored amount.
/// </summary>
public class HeldCallbackTests
{
    private const string Cid = "ws_CO_F3TEST";

    private static ShmsDbContext NewDb()
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static readonly MpesaService Mpesa = new(Options.Create(new MpesaConfig()), NullLogger<MpesaService>.Instance, Mock.Of<IHttpClientFactory>());

    private static MpesaCallbackLog Log(string? error, string receipt = "ULIQG6TEST", bool applied = false, int minutesAgo = 5) => new()
    {
        CheckoutRequestId = Cid,
        ResultCode = 0,
        Applied = applied,
        Error = error,
        ReceivedAt = DateTime.UtcNow.AddMinutes(-minutesAgo),
        RawJson = JsonSerializer.Serialize(new MpesaCallback
        {
            Body = new MpesaCallbackBody
            {
                stkCallback = new MpesaStkCallback
                {
                    CheckoutRequestID = Cid, ResultCode = 0, ResultDesc = "ok",
                    CallbackMetadata = new MpesaCallbackMetadata
                    {
                        Item = new List<MpesaCallbackItem>
                        {
                            new() { Name = "Amount", Value = JsonSerializer.SerializeToElement(20_000m) },
                            new() { Name = "MpesaReceiptNumber", Value = JsonSerializer.SerializeToElement(receipt) }
                        }
                    }
                }
            }
        })
    };

    [Fact]
    public void Held_marks_are_recognised_and_are_not_rejections()
    {
        CallbackLogMarks.IsHeld(CallbackLogMarks.Held).Should().BeTrue();
        CallbackLogMarks.IsRejected(CallbackLogMarks.Held).Should().BeFalse("a held callback can still be applied once M-Pesa confirms");
        CallbackLogMarks.IsHeld(CallbackLogMarks.Rejected).Should().BeFalse();
    }

    [Fact]
    public async Task The_receipt_is_taken_from_a_held_callback()
    {
        using var db = NewDb();
        var log = Log(CallbackLogMarks.Held);
        db.MpesaCallbackLogs.Add(log);
        await db.SaveChangesAsync();

        var held = await ConfirmedPaymentRecorder.HeldReceiptAsync(db, Cid, Mpesa);

        held.Should().NotBeNull();
        var h = held!.Value;
        h.Receipt.Should().Be("ULIQG6TEST");
        h.LogId.Should().Be(log.Id);
    }

    [Theory]
    [InlineData(true, false)]   // rejected by M-Pesa
    [InlineData(false, true)]   // already applied
    public async Task Rejected_or_applied_callbacks_give_no_receipt(bool rejected, bool applied)
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(Log(rejected ? CallbackLogMarks.Rejected : CallbackLogMarks.Held, applied: applied));
        await db.SaveChangesAsync();

        (await ConfirmedPaymentRecorder.HeldReceiptAsync(db, Cid, Mpesa)).Should().BeNull();
    }

    [Fact]
    public async Task A_malformed_receipt_is_ignored()
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(Log(CallbackLogMarks.Held, receipt: "not-a-receipt"));
        await db.SaveChangesAsync();

        (await ConfirmedPaymentRecorder.HeldReceiptAsync(db, Cid, Mpesa)).Should().BeNull();
    }

    [Theory]
    [InlineData(20, null, true)]       // first check at once
    [InlineData(20, 5, false)]         // too soon
    [InlineData(20, 10, true)]         // every 10 s while the tenant waits
    [InlineData(900, 60, false)]       // after 10 minutes, every 5 minutes
    [InlineData(900, 300, true)]
    public void A_held_prompt_is_asked_about_every_10_seconds_at_first(int ageSeconds, int? sinceSeconds, bool expected)
        => PromptCheckPlan.HeldCheckDue(TimeSpan.FromSeconds(ageSeconds), sinceSeconds is null ? null : TimeSpan.FromSeconds(sinceSeconds.Value))
            .Should().Be(expected);

    [Fact]
    public async Task Reconciliation_applies_a_held_callback_once_MPesa_says_paid()
    {
        using var db = NewDb();
        db.MpesaCallbackLogs.Add(Log(CallbackLogMarks.Held));
        await db.SaveChangesAsync();
        var mpesa = new Mock<IMpesaService>();
        mpesa.Setup(m => m.QuerySTKStatusAsync(Cid)).ReturnsAsync(new STKQueryResponse { CheckoutRequestID = Cid, ResultCode = "0", ResultDesc = "paid" });
        mpesa.Setup(m => m.ExtractPaymentDetails(It.IsAny<MpesaCallback>())).Returns(new MpesaPaymentDetails());
        var payments = new Mock<IPaymentService>();
        var healer = new ReconciliationHealer(db, mpesa.Object, payments.Object, NullLogger<ReconciliationHealer>.Instance);

        await healer.HealAsync(new[] { new ReconciliationController.Issue("StuckPrompt", "High", "Rent payment", Cid, 1m, "Stuck", DateTime.UtcNow.AddMinutes(-10), null, Cid, Key: "k") });

        payments.Verify(p => p.ProcessCallbackAsync(It.IsAny<MpesaCallback>()), Times.Once);
    }
}
