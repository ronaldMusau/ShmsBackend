using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

public class PaymentOutcomeNotifierTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    private static AttemptOutcome Outcome(string status, string? code = null, string? receipt = null)
        => PaymentAttemptOutcome.Describe(status, code, Now.AddMinutes(-1), Now, receipt);

    // ── What people are told ────────────────────────────────────────────────

    [Fact]
    public void Money_received_says_so_and_names_the_receipt()
    {
        var n = PaymentNoticeText.Build(Outcome(AttemptStatuses.Success, "0", "ABC123"), 1500m, "House A4", "Jane Wanjiru")!;
        n.Subject.Should().Contain("received");
        n.TenantMessage.Should().Contain("KES 1,500.").And.Contain("ABC123");
        n.StaffMessage.Should().Contain("Jane Wanjiru").And.Contain("ABC123");
        n.SendEmail.Should().BeTrue();
    }

    [Fact]
    public void Paid_at_mpesa_tells_the_tenant_not_to_pay_again()
    {
        var n = PaymentNoticeText.Build(Outcome(AttemptStatuses.PaidAtMpesa), 1500m, "House A4", "Jane Wanjiru")!;
        n.TenantMessage.Should().Contain("do not pay again");
        n.StaffMessage.Should().Contain("Do not send another prompt");
        n.SendEmail.Should().BeTrue();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2001")]
    [InlineData("1032")]
    [InlineData("1037")]
    [InlineData("1002")]
    [InlineData("2999")]
    public void A_failure_M_Pesa_reported_says_no_money_was_taken(string code)
    {
        var status = code == "1032" ? AttemptStatuses.Cancelled : AttemptStatuses.Failed;
        var n = PaymentNoticeText.Build(Outcome(status, code), 1500m, "House A4", "Jane Wanjiru")!;
        n.TenantMessage.Should().Contain("No money was taken");
        n.StaffMessage.Should().Contain("No money was taken");
        n.SendEmail.Should().BeFalse("a cancel or failed attempt is in-app and push only");
    }

    [Theory]
    [InlineData(AttemptStatuses.Processing)]
    [InlineData(AttemptStatuses.Unconfirmed)]
    public void An_unanswered_prompt_sends_nothing(string status)
        => PaymentNoticeText.Build(Outcome(status), 1500m, "House A4", "Jane Wanjiru").Should().BeNull();

    [Fact]
    public void Our_own_timeout_is_not_reported_as_a_failure()
    {
        // "Failed" with no M-Pesa result code is a timeout on our side: the customer may already have paid.
        PaymentNoticeText.Build(Outcome(AttemptStatuses.Failed, null), 1500m, "House A4", "Jane Wanjiru").Should().BeNull();
    }

    // ── Who gets it, and on which channels ──────────────────────────────────

    private static (ShmsDbContext Db, Mock<INotificationService> Notify, Mock<IEmailService> Email, Guid TenantId, Guid StaffId) Setup()
    {
        var options = new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new ShmsDbContext(options);
        var tenantId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Email = "jane@example.com", FirstName = "Jane", LastName = "Wanjiru" });
        db.Admins.Add(new Secretary { Id = staffId, Email = "sec@example.com", FirstName = "Sam", LastName = "Office" });
        db.SaveChanges();
        return (db, new Mock<INotificationService>(), new Mock<IEmailService>(), tenantId, staffId);
    }

    private static PaymentNotice Notice() => new("Payment received - House A4", "Tenant text", "Staff text");

    [Fact]
    public async Task The_tenant_gets_in_app_push_and_email_ignoring_preferences()
    {
        var (db, notify, email, tenantId, _) = Setup();
        using var _ = db;

        await new PaymentOutcomeNotifier(db, notify.Object, email.Object, NullLogger.Instance)
            .NotifyAsync(tenantId, null, Notice(), "Payment", Guid.NewGuid());

        // The forced send is the one that ignores in-app and push preferences.
        notify.Verify(n => n.SendForcedToUserAsync(tenantId.ToString(), "Tenant text", "payment", "Payment", It.IsAny<string?>()), Times.Once);
        notify.Verify(n => n.SendToUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
        email.Verify(e => e.SendPaymentOutcomeEmailAsync("jane@example.com", "Jane", "Payment received - House A4", "Tenant text"), Times.Once);
    }

    [Fact]
    public async Task A_notice_marked_no_email_is_in_app_and_push_only()
    {
        var (db, notify, email, tenantId, staffId) = Setup();
        using var _ = db;

        await new PaymentOutcomeNotifier(db, notify.Object, email.Object, NullLogger.Instance)
            .NotifyAsync(tenantId, staffId, new PaymentNotice("Did not go through", "Tenant text", "Staff text", SendEmail: false), "Payment", Guid.NewGuid());

        notify.Verify(n => n.SendForcedToUserAsync(tenantId.ToString(), "Tenant text", "payment", "Payment", It.IsAny<string?>()), Times.Once);
        notify.Verify(n => n.SendForcedToUserAsync(staffId.ToString(), "Staff text", "payment", "Payment", It.IsAny<string?>()), Times.Once);
        email.Verify(e => e.SendPaymentOutcomeEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_prompt_that_paid_nothing_opens_nothing()
    {
        var (db, notify, email, tenantId, staffId) = Setup();
        using var _ = db;
        var failed = PaymentNoticeText.Build(new AttemptOutcome(AttemptOutcomeKind.Cancelled, "You cancelled the prompt.", true, true), 1m, "House A4", "Jane Wanjiru")!;
        Assert.False(failed.OpensRecord);

        await new PaymentOutcomeNotifier(db, notify.Object, email.Object, NullLogger.Instance)
            .NotifyAsync(tenantId, staffId, failed, "Payment", Guid.NewGuid());

        notify.Verify(n => n.SendForcedToUserAsync(tenantId.ToString(), It.IsAny<string>(), "payment", null, null), Times.Once);
        notify.Verify(n => n.SendForcedToUserAsync(staffId.ToString(), It.IsAny<string>(), "payment", null, null), Times.Once);
    }

    [Fact]
    public void Money_received_opens_the_payment()
    {
        var paid = PaymentNoticeText.Build(new AttemptOutcome(AttemptOutcomeKind.Paid, "Payment received.", true, false), 1m, "House A4", "Jane Wanjiru")!;
        Assert.True(paid.OpensRecord);
    }

    [Fact]
    public async Task The_staff_member_who_started_a_pay_on_behalf_is_told_as_well()
    {
        var (db, notify, email, tenantId, staffId) = Setup();
        using var _ = db;

        await new PaymentOutcomeNotifier(db, notify.Object, email.Object, NullLogger.Instance)
            .NotifyAsync(tenantId, staffId, Notice(), "Payment", Guid.NewGuid());

        notify.Verify(n => n.SendForcedToUserAsync(staffId.ToString(), "Staff text", "payment", "Payment", It.IsAny<string?>()), Times.Once);
        email.Verify(e => e.SendPaymentOutcomeEmailAsync("sec@example.com", "Sam", "Payment received - House A4", "Staff text"), Times.Once);
    }

    [Fact]
    public async Task A_failing_channel_never_stops_the_others_or_the_caller()
    {
        var (db, notify, email, tenantId, staffId) = Setup();
        using var _ = db;
        notify.Setup(n => n.SendForcedToUserAsync(tenantId.ToString(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
              .ThrowsAsync(new InvalidOperationException("push is down"));

        var act = () => new PaymentOutcomeNotifier(db, notify.Object, email.Object, NullLogger.Instance)
            .NotifyAsync(tenantId, staffId, Notice(), "Payment", Guid.NewGuid());

        await act.Should().NotThrowAsync();
        email.Verify(e => e.SendPaymentOutcomeEmailAsync("jane@example.com", "Jane", It.IsAny<string>(), It.IsAny<string>()), Times.Once); // email still went
        email.Verify(e => e.SendPaymentOutcomeEmailAsync("sec@example.com", "Sam", It.IsAny<string>(), It.IsAny<string>()), Times.Once);  // and so did the staff member's
    }

    [Fact]
    public void Staff_notice_gives_the_real_reason_about_the_tenant()
    {
        var cancelled = PaymentAttemptOutcome.Describe(AttemptStatuses.Cancelled, "1032", DateTime.UtcNow, DateTime.UtcNow);
        var n = PaymentNoticeText.Build(cancelled, 1m, "House TEST-A", "Jane Wanjiru")!;
        n.StaffMessage.Should().Be("Jane Wanjiru: The tenant cancelled the prompt. No money was taken. (House TEST-A)");
        n.TenantMessage.Should().StartWith("You cancelled the prompt");
        n.SendEmail.Should().BeFalse();
    }
}
