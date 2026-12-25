using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// A prompt nobody answered must not lock the tenant out of paying (18 Dec 2026: a prompt with no PIN and no callback
/// blocked every new payment for over four hours). Only a sign of payment keeps blocking; an unanswered prompt blocks
/// only while it can still be paid on the phone. "No money was taken" is still never said without M-Pesa saying it.
/// </summary>
public class PromptExpiryTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
    private static bool Blocks(string status, TimeSpan age, string? desc = null, DateTime? processedAt = null)
        => AttemptStatuses.BlocksNewPrompt(status, desc, processedAt, Now - age, Now);

    [Theory]
    [InlineData(AttemptStatuses.Processing, 30)]
    [InlineData(AttemptStatuses.Processing, 85)]
    [InlineData(AttemptStatuses.Unconfirmed, 75)]
    public void A_prompt_that_can_still_be_paid_blocks_a_new_one(string status, int ageSeconds)
        => Blocks(status, TimeSpan.FromSeconds(ageSeconds)).Should().BeTrue();

    [Theory]
    [InlineData(AttemptStatuses.Processing, 91)]
    [InlineData(AttemptStatuses.Unconfirmed, 120)]
    public void An_unanswered_prompt_stops_blocking_once_mpesa_really_said_it_has_nothing(string status, int ageSeconds)
        => Blocks(status, TimeSpan.FromSeconds(ageSeconds), CallbackLogMarks.NoAnswer).Should().BeFalse();

    [Theory]
    [InlineData(AttemptStatuses.Processing, 91)]
    [InlineData(AttemptStatuses.Unconfirmed, 240)]
    public void Past_its_life_but_without_a_real_answer_from_mpesa_it_still_blocks(string status, int ageSeconds)
        // 25 Dec 2026: every check was rate limited, the PIN had been entered, and the payer was told "pay again"
        => Blocks(status, TimeSpan.FromSeconds(ageSeconds)).Should().BeTrue();

    [Theory]
    [InlineData(AttemptStatuses.Processing, 301)]
    [InlineData(AttemptStatuses.Unconfirmed, 261 * 60)] // the stuck prompt of 18 Dec
    public void If_mpesa_never_answers_it_stops_blocking_after_the_cap(string status, int ageSeconds)
        => Blocks(status, TimeSpan.FromSeconds(ageSeconds)).Should().BeFalse();

    [Fact]
    public void A_held_success_callback_keeps_blocking_until_mpesa_answers()
        => Blocks(AttemptStatuses.Unconfirmed, TimeSpan.FromHours(4), CallbackLogMarks.Held).Should().BeTrue();

    [Fact]
    public void Mpesa_saying_paid_keeps_blocking()
        => Blocks(AttemptStatuses.PaidAtMpesa, TimeSpan.FromDays(1)).Should().BeTrue();

    [Fact]
    public void Nothing_blocks_after_the_three_day_window()
        => Blocks(AttemptStatuses.PaidAtMpesa, TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1)).Should().BeFalse();

    [Fact]
    public void A_recorded_attempt_never_blocks()
        => Blocks(AttemptStatuses.Processing, TimeSpan.FromSeconds(20), processedAt: Now).Should().BeFalse();

    [Theory]
    [InlineData(AttemptStatuses.Success)]
    [InlineData(AttemptStatuses.Failed)]
    [InlineData(AttemptStatuses.Cancelled)]
    public void Final_answers_never_block(string status)
        => Blocks(status, TimeSpan.FromSeconds(20)).Should().BeFalse();

    [Fact]
    public void The_database_cut_offs_match_the_rule()
    {
        var (openSince, liveSince, askedSince) = AttemptStatuses.BlocksNewPromptSql(Now);
        openSince.Should().Be(Now - AttemptStatuses.OpenWindow);
        liveSince.Should().Be(Now - AttemptStatuses.PromptLife);
        askedSince.Should().Be(Now - AttemptStatuses.UnansweredCap);
        AttemptStatuses.PromptLife.Should().Be(TimeSpan.FromSeconds(90));
        AttemptStatuses.UnansweredCap.Should().BeGreaterThan(AttemptStatuses.PromptLife);
        PaymentAttemptOutcome.WaitingWindow.Should().BeLessThan(AttemptStatuses.PromptLife);
    }

    [Theory]
    [InlineData(AttemptStatuses.Unconfirmed, null)]
    [InlineData(AttemptStatuses.Processing, null)]
    [InlineData(AttemptStatuses.Failed, null)]
    public void An_expired_unanswered_prompt_lets_the_person_pay_again_without_claiming_no_money_was_taken(string status, string? code)
    {
        var o = PaymentAttemptOutcome.Describe(status, code, Now.AddMinutes(-6), Now, null, "Still confirming with M-Pesa (the screen stopped waiting)");
        o.Kind.Should().Be(AttemptOutcomeKind.NoAnswer);
        o.IsFinal.Should().BeFalse(); // still asked in the background: a later "paid" must reach the screen
        o.CanRetry.Should().BeTrue();
        o.Message.Should().NotContain("No money was taken").And.Contain("pay again").And.Contain("recorded automatically");
    }

    [Fact]
    public void A_held_prompt_is_still_confirming_however_old()
    {
        var o = PaymentAttemptOutcome.Describe(AttemptStatuses.Unconfirmed, null, Now.AddHours(-4), Now, null, CallbackLogMarks.Held);
        o.Kind.Should().Be(AttemptOutcomeKind.Confirming);
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void Within_the_prompts_life_it_is_still_confirming()
        => PaymentAttemptOutcome.Describe(AttemptStatuses.Processing, null, Now.AddSeconds(-75), Now).Kind.Should().Be(AttemptOutcomeKind.Confirming);

    [Fact]
    public void Once_mpesa_really_said_it_has_nothing_the_person_may_pay_again_within_about_a_minute_and_a_half()
        => PaymentAttemptOutcome.Describe(AttemptStatuses.Unconfirmed, null, Now.AddSeconds(-95), Now, null, CallbackLogMarks.NoAnswer)
            .CanRetry.Should().BeTrue();

    [Fact]
    public void Without_a_real_answer_from_mpesa_an_expired_prompt_is_still_confirming()
    {
        var o = PaymentAttemptOutcome.Describe(AttemptStatuses.Processing, null, Now.AddSeconds(-95), Now);
        o.Kind.Should().Be(AttemptOutcomeKind.Confirming);
        o.CanRetry.Should().BeFalse();
    }

    [Fact]
    public void A_late_paid_answer_replaces_the_unanswered_message()
        => PaymentAttemptOutcome.Describe(AttemptStatuses.PaidAtMpesa, null, Now.AddMinutes(-3), Now, null, CallbackLogMarks.NoAnswer)
            .Kind.Should().Be(AttemptOutcomeKind.PaidAwaitingReceipt);

    [Theory]
    [InlineData(true, 95, true)]    // M-Pesa really said "nothing yet" after the prompt's life
    [InlineData(false, 95, false)]  // checks refused or failed: we do not know if the PIN was entered
    [InlineData(false, 299, false)]
    [InlineData(false, 300, true)]  // never answered at all: released after the cap
    public void An_expired_prompt_is_called_unanswered_only_after_a_real_answer_or_the_cap(bool realAnswer, int ageSeconds, bool expected)
        => PromptCheckPlan.MayCallUnanswered(realAnswer, TimeSpan.FromSeconds(ageSeconds)).Should().Be(expected);

    [Theory]
    [InlineData("RATE_LIMITED", false)]
    [InlineData(MpesaService.NotAvailableYet, false)]
    [InlineData("The service request is processed successfully.", true)]
    [InlineData("", true)]
    public void Only_a_real_reply_from_mpesa_counts_as_an_answer(string desc, bool expected)
        => PromptCheckPlan.IsRealAnswer(new STKQueryResponse { ResultDesc = desc }).Should().Be(expected);

    [Fact]
    public void Staff_are_told_they_may_send_a_new_prompt()
    {
        var staff = PaymentAttemptOutcome.View(AttemptStatuses.Unconfirmed, null, Now.AddMinutes(-10), Now, null, forStaff: true);
        staff.Kind.Should().Be("NoAnswer");
        staff.CanRetry.Should().BeTrue();
        staff.Message.Should().Contain("send a new prompt").And.NotContain("your account");
    }

    [Fact]
    public void The_payer_is_told_once_the_prompt_expires_unanswered()
    {
        var o = PaymentAttemptOutcome.Describe(AttemptStatuses.Unconfirmed, null, Now.AddMinutes(-4), Now, null, CallbackLogMarks.NoAnswer);
        var notice = PaymentNoticeText.Build(o, 1m, "House BS5", "Ronald Ndolo");
        notice.Should().NotBeNull();
        notice!.Subject.Should().Be("Payment not confirmed - House BS5");
        notice.TenantMessage.Should().Contain("pay again").And.NotContain("No money was taken");
        notice.StaffMessage.Should().StartWith("Ronald Ndolo:").And.Contain("send a new prompt");
        notice.SendEmail.Should().BeFalse(); // in-app and push, like a failed attempt
    }

    [Fact]
    public void A_prompt_marked_as_unanswered_does_not_block()
        => Blocks(AttemptStatuses.Unconfirmed, TimeSpan.FromMinutes(5), CallbackLogMarks.NoAnswer).Should().BeFalse();

    [Fact]
    public void While_still_payable_no_notice_is_sent()
        => PaymentNoticeText.Build(PaymentAttemptOutcome.Describe(AttemptStatuses.Unconfirmed, null, Now.AddSeconds(-75), Now),
            1m, "House BS5", "Ronald").Should().BeNull();

    [Fact]
    public void The_unanswered_mark_fits_the_column()
        => CallbackLogMarks.NoAnswer.Length.Should().BeLessThanOrEqualTo(500);
}
