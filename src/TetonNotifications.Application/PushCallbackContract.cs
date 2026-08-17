using System.Globalization;
using System.Text.Json;

namespace TetonNotifications.Application;

public sealed record PushCallbackRequest(
    string EventId,
    string DeviceToken,
    string Status,
    JsonElement DeliveredAt);

public sealed record PushCallbackValidation(
    Dictionary<string, string[]> Errors,
    PushCallbackCommand? Command);

public static class PushCallbackContract
{
    public const int TokenMaxLength = 512;

    public static PushCallbackValidation Validate(PushCallbackRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateRequired(request.EventId, 200, "event_id", errors);
        ValidateRequired(request.DeviceToken, TokenMaxLength, "device_token", errors);
        if (request.Status != "delivered")
        {
            errors["status"] = ["Status must be 'delivered'."];
        }

        var deliveredAt = ParseTimestamp(request.DeliveredAt);
        if (deliveredAt is null)
        {
            errors["delivered_at"] = ["Delivered_at must be ISO-8601 text or Unix seconds."];
        }

        var command = errors.Count == 0
            ? new PushCallbackCommand(request.EventId, request.DeviceToken, deliveredAt!.Value)
            : null;
        return new PushCallbackValidation(errors, command);
    }

    private static DateTimeOffset? ParseTimestamp(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String &&
            TryParseAwareTimestamp(element.GetString(), out var timestamp))
        {
            return timestamp;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var seconds) &&
            double.IsFinite(seconds) && seconds >= 0)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(checked((long)Math.Round(seconds * 1000)));
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        return null;
    }

    private static bool TryParseAwareTimestamp(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrWhiteSpace(value) || !HasExplicitOffset(value))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.RoundtripKind,
                out timestamp))
        {
            return false;
        }

        timestamp = timestamp.ToUniversalTime();
        return true;
    }

    private static bool HasExplicitOffset(string value)
    {
        if (value.EndsWith('Z') || value.EndsWith('z'))
        {
            return true;
        }

        var timeSeparator = value.IndexOf('T');
        return timeSeparator >= 0 &&
               (value.LastIndexOf('+') > timeSeparator || value.LastIndexOf('-') > timeSeparator);
    }

    private static void ValidateRequired(
        string? value,
        int maximumLength,
        string field,
        IDictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = ["Value is required."];
        }
        else if (value.Length > maximumLength)
        {
            errors[field] = [$"Value must not exceed {maximumLength} characters."];
        }
    }
}
