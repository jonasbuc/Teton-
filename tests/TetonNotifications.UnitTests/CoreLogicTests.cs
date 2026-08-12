using System.Globalization;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure;

namespace TetonNotifications.UnitTests;

public sealed class CoreLogicTests
{
    [Fact]
    public void Fingerprint_NormalizesEquivalentTimestampOffsets()
    {
        var first = Command("body", Parse("2026-05-23T18:53:49Z"));
        var second = Command("body", Parse("2026-05-23T20:53:49+02:00"));

        Assert.Equal(PayloadFingerprint.Compute(first), PayloadFingerprint.Compute(second));
    }

    [Fact]
    public void Fingerprint_ChangesWhenImmutablePayloadChanges()
    {
        var first = Command("body one", Parse("2026-05-23T18:53:49Z"));
        var second = Command("body two", Parse("2026-05-23T18:53:49Z"));

        Assert.NotEqual(PayloadFingerprint.Compute(first), PayloadFingerprint.Compute(second));
    }

    [Theory]
    [InlineData(1, 50, 100)]
    [InlineData(2, 100, 200)]
    [InlineData(8, 5_000, 10_000)]
    public void RetryDelay_UsesEqualJitterWithinCappedExponentialRange(
        int attempt,
        double minimum,
        double maximum)
    {
        var settings = new RetrySettings(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), 0.5);

        var low = RetryPolicy.CalculateDelay(attempt, NotificationPriority.Normal, settings, 0);
        var high = RetryPolicy.CalculateDelay(attempt, NotificationPriority.Normal, settings, 1);

        Assert.Equal(minimum, low.TotalMilliseconds);
        Assert.Equal(maximum, high.TotalMilliseconds);
    }

    [Fact]
    public void HighPriorityRetry_UsesConfiguredFasterFactor()
    {
        var settings = new RetrySettings(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), 0.5);
        var normal = RetryPolicy.CalculateDelay(3, NotificationPriority.Normal, settings, 1);
        var high = RetryPolicy.CalculateDelay(3, NotificationPriority.High, settings, 1);

        Assert.Equal(normal / 2, high);
    }

    [Fact]
    public void RetryAfter_ParsesSecondsAndHttpDate()
    {
        var now = Parse("2026-05-23T18:53:49Z");

        Assert.Equal(now.AddSeconds(3), RetryPolicy.ParseRetryAfter("3", now));
        Assert.Equal(
            now.AddMinutes(1),
            RetryPolicy.ParseRetryAfter("Sat, 23 May 2026 18:54:49 GMT", now));
    }

    [Theory]
    [InlineData(DeliveryStatus.Accepted, true)]
    [InlineData(DeliveryStatus.Confirmed, true)]
    [InlineData(DeliveryStatus.Expired, true)]
    [InlineData(DeliveryStatus.Rejected, true)]
    [InlineData(DeliveryStatus.Pending, false)]
    public void TerminalState_IsExplicit(DeliveryStatus status, bool expected) =>
        Assert.Equal(expected, DeliveryState.IsTerminal(status));

    [Fact]
    public void TokenReference_DoesNotExposeToken()
    {
        const string token = "private-device-token";

        Assert.DoesNotContain(token, TokenReference.Create(token), StringComparison.Ordinal);
        Assert.Equal("***oken", TokenReference.Redact(token));
    }

    private static NotifyCommand Command(string body, DateTimeOffset occurredAt) => new(
        "evt_1",
        "user_1",
        "title",
        body,
        NotificationPriority.High,
        occurredAt);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
