using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

public class MissingMonthsNoticeTests
{
    [Fact]
    public void A_short_list_is_named_in_full()
    {
        var text = PaymentService.MissingMonthsNotice(new[] { "Test Tenant NoCredit (House TEST-A): November 2026" });
        text.Should().StartWith("1 missing rent month added: Test Tenant NoCredit (House TEST-A): November 2026.");
        text.Length.Should().BeLessThanOrEqualTo(500);
    }

    [Fact]
    public void A_long_list_fits_the_500_character_notification_and_counts_the_rest()
    {
        // 41 rows, as on 12 Dec 2026, overflowed the Notifications.Message column and the notice was lost.
        var rows = Enumerable.Range(1, 41).Select(i => $"Tenant Number {i} (House H{i}): November 2026").ToList();
        var text = PaymentService.MissingMonthsNotice(rows);
        text.Length.Should().BeLessThanOrEqualTo(500);
        text.Should().StartWith("41 missing rent months added: Tenant Number 1");
        text.Should().MatchRegex(@"and \d+ more\.");
        text.Should().Contain("24 hours");
    }
}
