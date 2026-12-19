using FluentAssertions;
using ShmsBackend.Api.Helpers;
using Xunit;

namespace ShmsBackend.Tests;

public class AppPinRulesTests
{
    [Theory]
    [InlineData("2580")]
    [InlineData("1357")]
    [InlineData("0921")]
    [InlineData("1123")]
    public void A_fair_pin_is_allowed(string pin) => AppPinRules.Problem(pin).Should().BeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData(" 123")]
    [InlineData("١٢٣٤")]   // non-ASCII digits
    [InlineData("0000")]
    [InlineData("7777")]
    [InlineData("1234")]
    [InlineData("0123")]
    [InlineData("6789")]
    [InlineData("9876")]
    [InlineData("3210")]
    public void An_easy_or_wrong_shaped_pin_is_refused(string? pin) => AppPinRules.Problem(pin).Should().NotBeNull();
}
