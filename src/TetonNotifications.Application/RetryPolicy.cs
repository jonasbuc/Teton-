using System.Globalization;
using TetonNotifications.Domain;

namespace TetonNotifications.Application;

public sealed record RetrySettings(
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    double HighPriorityDelayFactor);

public static class RetryPolicy
{
    public static TimeSpan CalculateDelay(
        int attemptNumber,
        NotificationPriority priority,
        RetrySettings settings,
        double jitterSample)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(jitterSample, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(jitterSample, 1);

        var exponent = Math.Min(attemptNumber - 1, 30);
        var ceilingMs = settings.BaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        ceilingMs = Math.Min(ceilingMs, settings.MaxDelay.TotalMilliseconds);
        if (priority == NotificationPriority.High)
        {
            ceilingMs *= settings.HighPriorityDelayFactor;
        }

        var equalJitter = 0.5 + (jitterSample * 0.5);
        return TimeSpan.FromMilliseconds(Math.Max(1, ceilingMs * equalJitter));
    }

    public static DateTimeOffset? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return now.AddSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                out var timestamp))
        {
            return timestamp.ToUniversalTime() < now ? now : timestamp.ToUniversalTime();
        }

        return null;
    }
}
