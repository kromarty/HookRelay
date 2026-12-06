using HookRelay.Core.Matching;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class EventTypeMatcherTests
{
    [Theory]
    [InlineData("order.created")]
    [InlineData("payment_succeeded")]
    [InlineData("user-deleted.v2")]
    [InlineData("a")]
    public void IsValidEventType_ValidFormats_ReturnsTrue(string eventType)
    {
        EventTypeMatcher.IsValidEventType(eventType).ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Order.Created")]
    [InlineData("order.*")]
    [InlineData("*")]
    [InlineData("order created")]
    [InlineData("order/created")]
    public void IsValidEventType_InvalidFormats_ReturnsFalse(string? eventType)
    {
        EventTypeMatcher.IsValidEventType(eventType).ShouldBeFalse();
    }

    [Fact]
    public void IsValidEventType_ExceedsMaxLength_ReturnsFalse()
    {
        var tooLong = new string('a', EventTypeMatcher.MaxEventTypeLength + 1);

        EventTypeMatcher.IsValidEventType(tooLong).ShouldBeFalse();
    }

    [Theory]
    [InlineData("*")]
    [InlineData("order.created")]
    [InlineData("order.*")]
    [InlineData("billing.invoice.*")]
    public void IsValidSubscriptionPattern_ValidPatterns_ReturnsTrue(string pattern)
    {
        EventTypeMatcher.IsValidSubscriptionPattern(pattern).ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(".*")]
    [InlineData("*.*")]
    [InlineData("order*")]
    [InlineData("order..*")]
    [InlineData("order.*.created")]
    [InlineData("Order.*")]
    public void IsValidSubscriptionPattern_InvalidPatterns_ReturnsFalse(string? pattern)
    {
        EventTypeMatcher.IsValidSubscriptionPattern(pattern).ShouldBeFalse();
    }

    [Theory]
    [InlineData("*", "order.created", true)]
    [InlineData("*", "invoice.paid", true)]
    [InlineData("order.created", "order.created", true)]
    [InlineData("order.created", "order.cancelled", false)]
    [InlineData("order.*", "order.created", true)]
    [InlineData("order.*", "order.item.added", true)]
    [InlineData("order.*", "order", false)]
    [InlineData("order.*", "order.", false)]
    [InlineData("order.*", "orders.created", false)]
    public void IsMatch_VariousPatterns_ReturnsExpectedResult(string pattern, string eventType, bool expected)
    {
        EventTypeMatcher.IsMatch(pattern, eventType).ShouldBe(expected);
    }

    [Fact]
    public void MatchesAny_WhenOnePatternMatches_ReturnsTrue()
    {
        var patterns = new[] { "invoice.paid", "order.*" };

        EventTypeMatcher.MatchesAny(patterns, "order.shipped").ShouldBeTrue();
        EventTypeMatcher.MatchesAny(patterns, "user.created").ShouldBeFalse();
    }
}

