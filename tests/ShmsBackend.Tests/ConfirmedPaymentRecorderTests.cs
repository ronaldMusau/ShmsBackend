using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Tests;

public class ConfirmedPaymentRecorderTests
{
    private static ShmsDbContext NewDb()
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static (Guid payId, string cid) SeedAutoRecordedRent(ShmsDbContext db)
    {
        var cid = "ws_CO_AUTO1";
        var pay = new PaymentRecord { Id = Guid.NewGuid(), Amount = 5000m, AmountPaid = 1m, Balance = 4999m, CheckoutRequestId = cid, PaymentStatus = PaymentTransactionStatus.PartiallyPaid };
        db.Payments.Add(pay);
        db.PaymentApplications.Add(new PaymentApplication { PaymentId = pay.Id, CheckoutRequestId = cid, MpesaReceiptNumber = string.Empty, AmountApplied = 1m, AppliedAt = DateTime.UtcNow });
        db.ReconciliationReviews.Add(new ReconciliationReview { IssueKey = "k", IssueType = "PaidAtMpesa", Source = "Rent payment", Reference = cid, Detail = "d", CheckoutRequestId = cid, Outcome = "AutoRecorded", Note = "Receipt to follow" });
        db.SaveChanges();
        return (pay.Id, cid);
    }

    [Fact]
    public async Task A_late_callback_only_fills_in_the_missing_receipt()
    {
        using var db = NewDb();
        var (payId, cid) = SeedAutoRecordedRent(db);

        (await ConfirmedPaymentRecorder.AttachLateReceiptAsync(db, cid, "ulcqg5qyig")).Should().BeTrue();

        var pay = await db.Payments.SingleAsync(p => p.Id == payId);
        pay.MpesaReceiptNumber.Should().Be("ULCQG5QYIG");
        pay.AmountPaid.Should().Be(1m, "money is never applied twice");
        (await db.PaymentApplications.SingleAsync()).MpesaReceiptNumber.Should().Be("ULCQG5QYIG");
        (await db.ReconciliationReviews.SingleAsync()).Note.Should().StartWith("Receipt ULCQG5QYIG");
    }

    [Fact]
    public async Task A_receipt_already_on_the_payment_is_never_overwritten()
    {
        using var db = NewDb();
        var (payId, cid) = SeedAutoRecordedRent(db);
        await ConfirmedPaymentRecorder.AttachLateReceiptAsync(db, cid, "ULCQG5QYIG");

        (await ConfirmedPaymentRecorder.AttachLateReceiptAsync(db, cid, "ZZZZZZZZZZ")).Should().BeFalse();
        (await db.Payments.SingleAsync(p => p.Id == payId)).MpesaReceiptNumber.Should().Be("ULCQG5QYIG");
    }

    [Fact]
    public async Task A_receipt_belonging_to_another_prompt_is_not_attached()
    {
        using var db = NewDb();
        var (payId, cid) = SeedAutoRecordedRent(db);
        db.PaymentApplications.Add(new PaymentApplication { PaymentId = Guid.NewGuid(), CheckoutRequestId = "ws_CO_OTHER", MpesaReceiptNumber = "ULCQG5QYIG", AmountApplied = 5m, AppliedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        (await ConfirmedPaymentRecorder.AttachLateReceiptAsync(db, cid, "ULCQG5QYIG")).Should().BeFalse();
        (await db.Payments.SingleAsync(p => p.Id == payId)).MpesaReceiptNumber.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_complaint_charge_recorded_automatically_gets_its_receipt()
    {
        using var db = NewDb();
        var complaint = new Complaint { Id = Guid.NewGuid() };
        db.Complaints.Add(complaint);
        db.ComplaintCheckoutAttempts.Add(new ComplaintCheckoutAttempt { ComplaintId = complaint.Id, CheckoutRequestId = "ws_CO_CMP", AttemptStatus = "Success", ResultDesc = ConfirmedPaymentRecorder.AutoMarker });
        await db.SaveChangesAsync();

        (await ConfirmedPaymentRecorder.AttachLateReceiptAsync(db, "ws_CO_CMP", "ULCQG5QYIG")).Should().BeTrue();
        (await db.ComplaintCheckoutAttempts.SingleAsync()).MpesaReceiptNumber.Should().Be("ULCQG5QYIG");
        (await db.Complaints.SingleAsync()).TenantChargeReceipt.Should().Be("ULCQG5QYIG");
    }

    [Fact]
    public void Only_callbacks_the_app_built_itself_count_as_recorded_by_us()
    {
        ConfirmedPaymentRecorder.IsRecordedByUs(ConfirmedPaymentRecorder.AutoMarker).Should().BeTrue();
        ConfirmedPaymentRecorder.IsRecordedByUs(ConfirmedPaymentRecorder.StaffMarker).Should().BeTrue();
        ConfirmedPaymentRecorder.IsRecordedByUs("The service request is processed successfully.").Should().BeFalse();
        ConfirmedPaymentRecorder.IsRecordedByUs(null).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, true)]     // after a restart: ask again at once (the first answer is on record)
    [InlineData(30, false)]      // too soon after the first "paid"
    [InlineData(60, true)]
    public void The_second_confirmation_waits_a_minute(int? sinceSeconds, bool expected)
        => PromptCheckPlan.SecondConfirmationDue(sinceSeconds is null ? null : TimeSpan.FromSeconds(sinceSeconds.Value)).Should().Be(expected);
}
