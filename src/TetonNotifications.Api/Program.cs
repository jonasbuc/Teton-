using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TetonNotifications.Application;
using TetonNotifications.Domain;
using TetonNotifications.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
});
builder.Services.AddNotificationInfrastructure(builder.Configuration);

var app = builder.Build();
app.UseExceptionHandler();
await app.Services.ApplyNotificationMigrationsAsync(app.Lifetime.ApplicationStopping);

app.MapPost("/notify", async (
    NotifyRequest request,
    INotificationService service,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var validation = ApiValidation.Validate(request);
    if (validation.Errors.Count > 0)
    {
        return Results.ValidationProblem(validation.Errors);
    }

    try
    {
        var command = new NotifyCommand(
            request.EventId,
            request.RecipientUserId,
            request.Title,
            request.Body,
            validation.Priority!.Value,
            validation.OccurredAt!.Value);
        var result = await service.AcceptAsync(command, cancellationToken);
        logger.LogInformation(
            "Notification accepted EventId {EventId} RecipientUserId {RecipientUserId} Priority {Priority} Duplicate {Duplicate}",
            command.EventId,
            command.RecipientUserId,
            command.Priority.ToString().ToLowerInvariant(),
            result.IsDuplicate);
        return Results.Accepted(
            $"/events/{Uri.EscapeDataString(result.EventId)}",
            new NotifyResponse(result.EventId, "accepted"));
    }
    catch (EventIdConflictException exception)
    {
        return Results.Conflict(new ProblemDetailsResponse(
            "Event id conflict",
            exception.Message,
            StatusCodes.Status409Conflict));
    }
});

app.MapPost("/devices", async (
    RegisterDeviceRequest request,
    INotificationService service,
    CancellationToken cancellationToken) =>
{
    var validation = ApiValidation.Validate(request);
    if (validation.Errors.Count > 0)
    {
        return Results.ValidationProblem(validation.Errors);
    }

    await service.RegisterDeviceAsync(
        new RegisterDeviceCommand(request.UserId, request.Token, validation.Platform!.Value),
        cancellationToken);
    return Results.Ok(new DeviceResponse(request.Token, "registered"));
});

app.MapDelete("/devices/{token}", async (
    string token,
    INotificationService service,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(token) || token.Length > ApiValidation.TokenMaxLength)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["token"] = ["Token is required and must not exceed 512 characters."]
        });
    }

    await service.RemoveDeviceAsync(token, cancellationToken);
    return Results.NoContent();
});

app.MapGet("/events/{eventId}", async (
    string eventId,
    INotificationService service,
    CancellationToken cancellationToken) =>
{
    var result = await service.GetEventAsync(eventId, cancellationToken);
    if (result is null)
    {
        return Results.NotFound(new ProblemDetailsResponse(
            "Event not found",
            $"No notification event exists for id '{eventId}'.",
            StatusCodes.Status404NotFound));
    }

    return Results.Ok(new EventResponse(
        result.EventId,
        result.RecipientUserId,
        result.Priority,
        result.OccurredAt,
        result.AcceptedAt,
        result.Sequence,
        result.Status,
        result.CompletedAt,
        result.Devices.Select(device => new DeliveryResponse(
            TokenReference.Redact(device.Token),
            TokenReference.Create(device.Token),
            device.Platform,
            device.Status,
            device.AttemptCount,
            device.LastGatewayStatus,
            device.LastErrorCode,
            device.LastError,
            device.AcceptedByGatewayAt,
            device.ConfirmedAt)).ToArray()));
});

app.MapPost("/callbacks/push", async (
    PushCallbackRequest request,
    INotificationService service,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var validation = ApiValidation.Validate(request);
    if (validation.Errors.Count > 0)
    {
        return Results.ValidationProblem(validation.Errors);
    }

    var result = await service.ConfirmAsync(
        new PushCallbackCommand(request.EventId, request.DeviceToken, validation.DeliveredAt!.Value),
        cancellationToken);
    logger.LogInformation(
        "Push callback processed EventId {EventId} TokenRef {TokenRef} Result {Result}",
        request.EventId,
        TokenReference.Create(request.DeviceToken),
        result.ToString().ToLowerInvariant());
    return Results.NoContent();
});

app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/health/ready", async (DatabaseReadiness readiness, CancellationToken cancellationToken) =>
    await readiness.IsReadyAsync(cancellationToken)
        ? Results.Ok(new { status = "healthy" })
        : Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable));
app.MapGet("/metrics", async (NotificationMetrics metrics, CancellationToken cancellationToken) =>
    Results.Text(
        await metrics.RenderPrometheusAsync(cancellationToken),
        "text/plain; version=0.0.4; charset=utf-8"));

app.Run();

public partial class Program;

public sealed record NotifyRequest(
    string EventId,
    string RecipientUserId,
    string Title,
    string Body,
    string Priority,
    string OccurredAt);

public sealed record RegisterDeviceRequest(string UserId, string Token, string Platform);

public sealed record PushCallbackRequest(
    string EventId,
    string DeviceToken,
    string Status,
    JsonElement DeliveredAt);

public sealed record NotifyResponse(string EventId, string Status);
public sealed record DeviceResponse(string Token, string Status);
public sealed record ProblemDetailsResponse(string Title, string Detail, int Status);

public sealed record EventResponse(
    string EventId,
    string RecipientUserId,
    NotificationPriority Priority,
    DateTimeOffset OccurredAt,
    DateTimeOffset AcceptedAt,
    long Sequence,
    NotificationEventStatus Status,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<DeliveryResponse> Devices);

public sealed record DeliveryResponse(
    string Token,
    string TokenRef,
    DevicePlatform Platform,
    DeliveryStatus Status,
    int AttemptCount,
    int? LastGatewayStatus,
    string? LastErrorCode,
    string? LastError,
    DateTimeOffset? AcceptedByGatewayAt,
    DateTimeOffset? ConfirmedAt);

internal static class ApiValidation
{
    public const int TokenMaxLength = 512;

    public static NotifyValidation Validate(NotifyRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateRequired(request.EventId, 200, "event_id", errors);
        ValidateRequired(request.RecipientUserId, 200, "recipient_user_id", errors);
        ValidateRequired(request.Title, 256, "title", errors);
        ValidateRequired(request.Body, 4096, "body", errors);

        NotificationPriority? priority = request.Priority switch
        {
            "high" => NotificationPriority.High,
            "normal" => NotificationPriority.Normal,
            _ => null
        };
        if (priority is null)
        {
            errors["priority"] = ["Priority must be 'high' or 'normal'."];
        }

        DateTimeOffset? occurredAt = TryParseAwareTimestamp(request.OccurredAt, out var parsed) ? parsed : null;
        if (occurredAt is null)
        {
            errors["occurred_at"] = ["Occurred_at must be an offset-aware ISO-8601 timestamp."];
        }

        return new NotifyValidation(errors, priority, occurredAt);
    }

    public static DeviceValidation Validate(RegisterDeviceRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateRequired(request.UserId, 200, "user_id", errors);
        ValidateRequired(request.Token, TokenMaxLength, "token", errors);
        DevicePlatform? platform = request.Platform switch
        {
            "ios" => DevicePlatform.Ios,
            "android" => DevicePlatform.Android,
            "web" => DevicePlatform.Web,
            _ => null
        };
        if (platform is null)
        {
            errors["platform"] = ["Platform must be 'ios', 'android', or 'web'."];
        }

        return new DeviceValidation(errors, platform);
    }

    public static CallbackValidation Validate(PushCallbackRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateRequired(request.EventId, 200, "event_id", errors);
        ValidateRequired(request.DeviceToken, TokenMaxLength, "device_token", errors);
        if (request.Status != "delivered")
        {
            errors["status"] = ["Status must be 'delivered'."];
        }

        var deliveredAt = ParseCallbackTimestamp(request.DeliveredAt);
        if (deliveredAt is null)
        {
            errors["delivered_at"] = ["Delivered_at must be ISO-8601 text or Unix seconds."];
        }

        return new CallbackValidation(errors, deliveredAt);
    }

    private static DateTimeOffset? ParseCallbackTimestamp(JsonElement element)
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
        if (timeSeparator < 0)
        {
            return false;
        }

        return value.LastIndexOf('+') > timeSeparator || value.LastIndexOf('-') > timeSeparator;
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

internal sealed record NotifyValidation(
    Dictionary<string, string[]> Errors,
    NotificationPriority? Priority,
    DateTimeOffset? OccurredAt);

internal sealed record DeviceValidation(
    Dictionary<string, string[]> Errors,
    DevicePlatform? Platform);

internal sealed record CallbackValidation(
    Dictionary<string, string[]> Errors,
    DateTimeOffset? DeliveredAt);
