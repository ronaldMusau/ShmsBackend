using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>F5 (M-Pesa fraud review): a success callback naming a different phone from the one prompted is flagged.</summary>
public class CallbackPhoneCheckTests
{
    [Theory]
    [InlineData("0113757084", "254113757084", true)]
    [InlineData("0712345678", "254712345678", true)]
    [InlineData("+254712345678", "254712345678", true)]
    [InlineData("0712345678", "254799999999", false)]
    [InlineData("0712345678", "2547******78", true)]    // masked by Safaricom: the shown digits agree
    [InlineData("0712345678", "2547******99", false)]   // masked, but the shown digits differ
    [InlineData("0712345678", "2547********", null)]    // too few digits shown to tell
    [InlineData("0712345678", null, null)]              // no phone in the callback
    [InlineData(null, "254712345678", null)]            // no phone stored for the prompt
    public void The_callback_phone_is_compared_with_the_prompted_phone(string? prompted, string? fromCallback, bool? expected)
        => CallbackPhoneCheck.Matches(prompted, fromCallback).Should().Be(expected);

    [Theory]
    [InlineData("0712345678", "254712345678")]
    [InlineData("712345678", "254712345678")]
    [InlineData("+254 712 345 678", "254712345678")]
    [InlineData("0113757084", "254113757084")]
    public void Numbers_are_put_in_one_form(string phone, string expected)
        => CallbackPhoneCheck.Normalize(phone).Should().Be(expected);

    [Fact]
    public void Messages_show_only_part_of_the_number()
        => CallbackPhoneCheck.Mask("0712345678").Should().Be("2547****678");
}
