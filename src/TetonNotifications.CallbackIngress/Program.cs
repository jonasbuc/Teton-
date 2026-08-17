using System.Text.Json;
using System.Text.Json.Serialization;
using TetonNotifications.Application;
using TetonNotifications.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
});
builder.Services.AddNotificationPersistence(builder.Configuration);

var app = builder.Build();
app.UseExceptionHandler();
await app.Services.ApplyNotificationMigrationsAsync(app.Lifetime.ApplicationStopping);

app.MapPost("/callbacks/push", async (
    PushCallbackRequest request,
    INotificationService service,
    ILogger<CallbackIngressProgram> logger,
    CancellationToken cancellationToken) =>
{
    var validation = PushCallbackContract.Validate(request);
    if (validation.Errors.Count > 0)
    {
        return Results.ValidationProblem(validation.Errors);
    }

    var result = await service.ConfirmAsync(validation.Command!, cancellationToken);
    logger.LogInformation(
        "Push callback persisted EventId {EventId} TokenRef {TokenRef} Result {Result}",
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

app.Run();

public partial class CallbackIngressProgram;
