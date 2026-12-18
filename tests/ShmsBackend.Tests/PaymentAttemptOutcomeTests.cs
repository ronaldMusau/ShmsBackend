using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// The rule these tests protect: "no money was taken" may only be said when M-Pesa itself reported a failure.
/// Our own timeouts, unknown statuses and missing answers must never read as a failure, because the customer may have paid
/// (this is what happened with receipt ULBQG5LFUG on 11 Dec 2026).
/// </summary>
public class PaymentAttemptOutcomeTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 33, 0, DateTimeKind.Utc);
    private static AttemptOutcome Describe(string? status, string? code = null, int ageSeconds = 10, string? receipt = null)
        => PaymentAttemptOutcome.Describe(status, code, Now.AddSeconds(-ageSeconds), Now, receipt);

    [Fact]
    public void Fresh_processing_attempt_says_check_your_phone()
    {
        var o = Describe(AttemptStatuses.Processing, ageSeconds: 30);
        o.Kind.Should().Be(AttemptOutcomeKind.Waiting);
        o.IsFinal.Should().BeFalse();
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void Processing_attempt_past_the_waiting_window_says_confirming_not_failed()
    {
        // Past the 60-second waiting window but within the 90 seconds the prompt can still be paid.
        var o = Describe(AttemptStatuses.Processing, ageSeconds: 75);
        o.Kind.Should().Be(AttemptOutcomeKind.Confirming);
        o.CanRetry.Should().BeFalse();
        o.Message.Should().Contain("do not pay again");
    }

    [Theory]
    [InlineData("Timed out - client gave up waiting")]
    [InlineData("Timed out - no callback received")]
    public void Failed_row_without_an_mpesa_result_code_is_still_confirming(string ourOwnTimeoutText)
    {
        // These are the exact rows our screens and sweep wrote before M-Pesa answered.
        var o = Describe(AttemptStatuses.Failed, code: null);
        o.Kind.Should().Be(AttemptOutcomeKind.Confirming, ourOwnTimeoutText);
        o.IsFinal.Should().BeFalse();
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void Failed_row_with_a_blank_result_code_is_still_confirming()
        => Describe(AttemptStatuses.Failed, code: "  ").Kind.Should().Be(AttemptOutcomeKind.Confirming);

    [Fact]
    public void Unconfirmed_attempt_is_confirming()
        => Describe(AttemptStatuses.Unconfirmed).Kind.Should().Be(AttemptOutcomeKind.Confirming);

    [Fact]
    public void Paid_at_mpesa_without_receipt_is_not_final_and_blocks_retry()
    {
        var o = Describe(AttemptStatuses.PaidAtMpesa);
        o.Kind.Should().Be(AttemptOutcomeKind.PaidAwaitingReceipt);
        o.IsFinal.Should().BeFalse();
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void Success_shows_the_receipt()
    {
        var o = Describe(AttemptStatuses.Success, receipt: "ULBQG5LFUG");
        o.Kind.Should().Be(AttemptOutcomeKind.Paid);
        o.IsFinal.Should().BeTrue();
        o.Message.Should().Contain("ULBQG5LFUG");
        o.CanRetry.Should().BeFalse();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1001")]
    public void Insufficient_balance_is_final_and_retryable(string code)
    {
        var o = Describe(AttemptStatuses.Failed, code);
        o.Kind.Should().Be(AttemptOutcomeKind.InsufficientFunds);
        o.Message.Should().Contain("balance").And.Contain("No money was taken");
        o.IsFinal.Should().BeTrue();
        o.CanRetry.Should().BeTrue();
    }

    [Fact]
    public void Wrong_pin_is_final_and_retryable()
    {
        var o = Describe(AttemptStatuses.Failed, "2001");
        o.Kind.Should().Be(AttemptOutcomeKind.WrongPin);
        o.Message.Should().Contain("PIN").And.Contain("No money was taken");
        o.CanRetry.Should().BeTrue();
    }

    [Theory]
    [InlineData(AttemptStatuses.Cancelled, null)]
    [InlineData(AttemptStatuses.Failed, "1032")]
    public void Cancelled_on_the_phone_is_final_and_retryable(string status, string? code)
    {
        var o = Describe(status, code);
        o.Kind.Should().Be(AttemptOutcomeKind.Cancelled);
        o.Message.Should().Contain("No money was taken");
        o.CanRetry.Should().BeTrue();
    }

    [Fact]
    public void Expired_prompt_is_final_and_retryable()
    {
        var o = Describe(AttemptStatuses.Failed, "1037");
        o.Kind.Should().Be(AttemptOutcomeKind.Expired);
        o.CanRetry.Should().BeTrue();
    }

    [Fact]
    public void Unknown_mpesa_failure_code_is_a_final_failure_that_can_be_retried()
    {
        var o = Describe(AttemptStatuses.Failed, "9999");
        o.Kind.Should().Be(AttemptOutcomeKind.Failed);
        o.IsFinal.Should().BeTrue();
        o.CanRetry.Should().BeTrue();
    }

    [Fact]
    public void Unknown_status_is_never_treated_as_a_failure()
    {
        var o = Describe("SomethingNew");
        o.Kind.Should().Be(AttemptOutcomeKind.Confirming);
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void Null_status_is_never_treated_as_a_failure()
        => Describe(null).Kind.Should().Be(AttemptOutcomeKind.Confirming);

    [Theory]
    [InlineData(AttemptStatuses.Processing, null, 10)]
    [InlineData(AttemptStatuses.Processing, null, 500)]
    [InlineData(AttemptStatuses.Unconfirmed, null, 10)]
    [InlineData(AttemptStatuses.PaidAtMpesa, null, 10)]
    [InlineData(AttemptStatuses.Failed, null, 10)]
    [InlineData("Unknown", null, 10)]
    public void Only_a_real_mpesa_failure_may_say_no_money_was_taken(string status, string? code, int age)
        => Describe(status, code, age).Message.Should().NotContain("No money was taken");

    [Theory]
    [InlineData(AttemptStatuses.Processing, true)]
    [InlineData(AttemptStatuses.Unconfirmed, true)]
    [InlineData(AttemptStatuses.PaidAtMpesa, true)]
    [InlineData(AttemptStatuses.Success, false)]
    [InlineData(AttemptStatuses.Failed, false)]
    [InlineData(AttemptStatuses.Cancelled, false)]
    [InlineData(null, false)]
    public void IsOpen_blocks_a_new_prompt_only_while_mpesa_has_not_answered(string? status, bool expected)
        => AttemptStatuses.IsOpen(status).Should().Be(expected);

    [Fact]
    public void Staff_wording_keeps_the_decision_and_speaks_about_the_tenant()
    {
        var tenant = PaymentAttemptOutcome.View(AttemptStatuses.Cancelled, "1032", Now.AddSeconds(-30), Now, null, forStaff: false);
        var staff = PaymentAttemptOutcome.View(AttemptStatuses.Cancelled, "1032", Now.AddSeconds(-30), Now, null, forStaff: true);

        tenant.Message.Should().StartWith("You cancelled");
        staff.Message.Should().StartWith("The tenant cancelled");
        staff.IsFinal.Should().Be(tenant.IsFinal);
        staff.CanRetry.Should().Be(tenant.CanRetry);
        staff.Kind.Should().Be("Cancelled");
    }

    [Fact]
    public void Staff_are_never_told_to_retry_while_mpesa_is_still_confirming()
    {
        // Past the waiting window but still within the prompt's life on the phone.
        var staff = PaymentAttemptOutcome.View(AttemptStatuses.Unconfirmed, null, Now.AddSeconds(-75), Now, null, forStaff: true);
        staff.Kind.Should().Be("Confirming");
        staff.CanRetry.Should().BeFalse();
        staff.IsFinal.Should().BeFalse();
        staff.Message.Should().Contain("Do not send another prompt");
    }

    [Theory]
    [InlineData(AttemptStatuses.Processing, null, 30)]
    [InlineData(AttemptStatuses.Unconfirmed, null, 300)]
    [InlineData(AttemptStatuses.PaidAtMpesa, "0", 300)]
    [InlineData(AttemptStatuses.Failed, "1", 60)]
    [InlineData(AttemptStatuses.Failed, "2001", 60)]
    [InlineData(AttemptStatuses.Failed, "1037", 60)]
    public void Staff_messages_never_say_you_to_the_staff_member_about_the_tenants_phone(string status, string? code, int age)
    {
        var staff = PaymentAttemptOutcome.View(status, code, Now.AddSeconds(-age), Now, null, forStaff: true);
        staff.Message.Should().NotContain("your phone").And.NotContain("Your M-Pesa").And.NotContain("your payment");
    }
}
