using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

public class PromptCheckPlanTests
{
    [Theory]
    [InlineData(5, null, false)]      // too early
    [InlineData(10, null, true)]      // first check
    [InlineData(25, 10, false)]       // asked 10 s ago
    [InlineData(30, 20, true)]        // 20 s since last check
    [InlineData(120, 10, false)]      // until the 5-minute cap: every 20 s, so an expired prompt gets M-Pesa's real answer fast
    [InlineData(120, 20, true)]
    [InlineData(400, 30, false)]      // past 5 min: every minute
    [InlineData(400, 60, true)]
    [InlineData(900, 120, false)]     // past 10 min: every 5 minutes
    [InlineData(900, 300, true)]
    public void IsDue_follows_the_schedule(int ageSeconds, int? sinceLastSeconds, bool expected)
    {
        var since = sinceLastSeconds is null ? (TimeSpan?)null : TimeSpan.FromSeconds(sinceLastSeconds.Value);
        PromptCheckPlan.IsDue(TimeSpan.FromSeconds(ageSeconds), since).Should().Be(expected);
    }

    [Fact]
    public void IsDue_stops_after_the_three_day_window()
        => PromptCheckPlan.IsDue(AttemptStatuses.OpenWindow + TimeSpan.FromMinutes(1), null).Should().BeFalse();

    [Theory]
    [InlineData("1", PromptAnswer.NotPaid)]
    [InlineData("2001", PromptAnswer.NotPaid)]
    [InlineData("1032", PromptAnswer.NotPaid)]
    [InlineData("1037", PromptAnswer.NotPaid)]
    [InlineData("4999", PromptAnswer.NoAnswer)]   // still processing is never a failure
    [InlineData("", PromptAnswer.NoAnswer)]
    [InlineData(null, PromptAnswer.NoAnswer)]
    public void Interpret_reads_the_mpesa_code(string? code, PromptAnswer expected)
        => PromptCheckPlan.Interpret(code, "x", TimeSpan.FromMinutes(5)).Should().Be(expected);

    [Fact]
    public void Interpret_rate_limited_is_not_an_answer()
        => PromptCheckPlan.Interpret(null, "RATE_LIMITED", TimeSpan.FromMinutes(5)).Should().Be(PromptAnswer.RateLimited);

    [Fact]
    public void Paid_answer_waits_for_the_callback_first()
        => PromptCheckPlan.Interpret("0", "ok", TimeSpan.FromSeconds(60)).Should().Be(PromptAnswer.PaidWaitForCallback);

    [Fact]
    public void Paid_answer_after_the_grace_period_is_marked()
        => PromptCheckPlan.Interpret("0", "ok", TimeSpan.FromSeconds(90)).Should().Be(PromptAnswer.PaidMarkNow);

    [Fact]
    public async Task Scanner_lists_a_PaidAtMpesa_attempt_at_once_for_the_accountants()
    {
        var options = new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new ShmsDbContext(options);
        db.ComplaintCheckoutAttempts.Add(new ComplaintCheckoutAttempt
        {
            ComplaintId = Guid.NewGuid(), Amount = 3, CheckoutRequestId = "ws_CO_TEST", AttemptStatus = AttemptStatuses.PaidAtMpesa,
            CreatedAt = DateTime.UtcNow.AddMinutes(-2)
        });
        await db.SaveChangesAsync();

        var scan = await new ReconciliationScanner(db).ScanAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));

        scan.Open.Should().Contain(i => i.Type == "PaidAtMpesa" && i.CheckoutRequestId == "ws_CO_TEST");
    }

    [Fact]
    public async Task Scanner_does_not_list_a_PaidAtMpesa_attempt_that_was_later_settled()
    {
        var options = new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new ShmsDbContext(options);
        db.ComplaintCheckoutAttempts.Add(new ComplaintCheckoutAttempt
        {
            ComplaintId = Guid.NewGuid(), Amount = 3, CheckoutRequestId = "ws_CO_DONE", AttemptStatus = AttemptStatuses.PaidAtMpesa,
            CreatedAt = DateTime.UtcNow.AddMinutes(-2), ProcessedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var scan = await new ReconciliationScanner(db).ScanAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));

        scan.Open.Should().NotContain(i => i.Type == "PaidAtMpesa");
    }
}
