using System.Globalization;
using System.Text.Json;
using EventDriven;
using EventDriven.Application;
using EventDriven.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();

var options = TicketingOptions.FromEnvironment();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<SqliteEventTicketingStore>();
builder.Services.AddSingleton<IEventTicketingStore>(services => services.GetRequiredService<SqliteEventTicketingStore>());
builder.Services.AddSingleton<ITicketingService, TicketingService>();
builder.Services.AddSingleton<IEventPublisher, LoggingEventPublisher>();
builder.Services.AddHostedService<OutboxDispatcher>();

var app = builder.Build();
var store = app.Services.GetRequiredService<SqliteEventTicketingStore>();
await store.InitializeAsync(Path.Combine(AppContext.BaseDirectory, "test-fixtures.yaml"));

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapPost("/reservations", async (HttpContext context, ITicketingService service, TicketingOptions settings, ILogger<Program> logger) =>
{
    var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
    var request = await TryReadJsonAsync<ReservationRequest>(context);
    if (request is null)
    {
        return Error("INVALID_REQUEST", "The request body must be valid JSON.");
    }

    var outcome = await WaitForCommandAsync(service.ReserveAsync(idempotencyKey, request), settings, logger);
    return Write(outcome, StatusCodes.Status201Created);
})
    .WithName("CreateReservation")
    .WithSummary("Reserve tickets for an event session")
    .Produces<ReservationResponse>(StatusCodes.Status201Created)
    .Produces<ApiError>(StatusCodes.Status400BadRequest)
    .Produces<ApiError>(StatusCodes.Status404NotFound)
    .Produces<ApiError>(StatusCodes.Status409Conflict)
    .Produces<ApiError>(StatusCodes.Status504GatewayTimeout);

app.MapGet("/reservations/{reservationId}", async (string reservationId, ITicketingService service) =>
{
    if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
    {
        return Error("INVALID_REQUEST", "reservationId must be a UUID.");
    }

    return Write(await service.GetReservationAsync(parsedId), StatusCodes.Status200OK);
})
    .WithName("GetReservation")
    .WithSummary("Get the current state of a reservation")
    .Produces<ReservationResponse>(StatusCodes.Status200OK)
    .Produces<ApiError>(StatusCodes.Status400BadRequest)
    .Produces<ApiError>(StatusCodes.Status404NotFound);

app.MapGet("/events/{eventId}/sessions/{date}/availability", async (string eventId, string date, ITicketingService service) =>
{
    if (string.IsNullOrWhiteSpace(eventId)
        || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sessionDate))
    {
        return Error("INVALID_REQUEST", "eventId and a valid yyyy-MM-dd date are required.");
    }

    return Write(await service.GetAvailabilityAsync(eventId, sessionDate), StatusCodes.Status200OK);
})
    .WithName("GetSessionAvailability")
    .WithSummary("Get ticket counts for an event session")
    .Produces<AvailabilityResponse>(StatusCodes.Status200OK)
    .Produces<ApiError>(StatusCodes.Status400BadRequest)
    .Produces<ApiError>(StatusCodes.Status404NotFound);

app.MapPost("/reservations/{reservationId}/payments", async (
    HttpContext context, string reservationId, ITicketingService service, TicketingOptions settings, ILogger<Program> logger) =>
{
    if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
    {
        return Error("INVALID_REQUEST", "reservationId must be a UUID.");
    }

    var request = await TryReadJsonAsync<PaymentRequest>(context);
    if (request is null)
    {
        return Error("INVALID_REQUEST", "The request body must be valid JSON.");
    }

    var latency = 0;
    var latencyText = context.Request.Query["latencyMs"].ToString();
    if (latencyText.Length > 0
        && (!int.TryParse(latencyText, NumberStyles.None, CultureInfo.InvariantCulture, out latency) || latency < 0))
    {
        return Error("INVALID_REQUEST", "latencyMs must be a non-negative integer.");
    }

    var simulateFailure = false;
    var failureText = context.Request.Query["simulateFailure"].ToString();
    if (failureText.Length > 0 && !bool.TryParse(failureText, out simulateFailure))
    {
        return Error("INVALID_REQUEST", "simulateFailure must be true or false.");
    }

    var outcome = await WaitForCommandAsync(
        service.PayAsync(parsedId, request.PaymentRequestId ?? string.Empty, latency, simulateFailure), settings, logger);
    return Write(outcome, StatusCodes.Status200OK);
})
    .WithName("PayReservation")
    .WithSummary("Simulate payment for a reservation")
    .Produces<ReservationResponse>(StatusCodes.Status200OK)
    .Produces<ApiError>(StatusCodes.Status400BadRequest)
    .Produces<ApiError>(StatusCodes.Status402PaymentRequired)
    .Produces<ApiError>(StatusCodes.Status404NotFound)
    .Produces<ApiError>(StatusCodes.Status409Conflict)
    .Produces<ApiError>(StatusCodes.Status504GatewayTimeout);

app.Run();

static IResult Write<T>(TicketingOutcome<T> outcome, int successStatusCode) where T : class =>
    outcome.Succeeded
        ? Results.Json(outcome.Value, TicketingJson.Options, statusCode: successStatusCode)
        : Results.Json(outcome.Failure, TicketingJson.Options, statusCode: GetStatusCode(outcome.Failure!.Reason));

static IResult Error(string reason, string message) =>
    Results.Json(new ApiError(reason, message), TicketingJson.Options, statusCode: GetStatusCode(reason));

static async Task<T?> TryReadJsonAsync<T>(HttpContext context)
{
    if (!context.Request.HasJsonContentType())
    {
        return default;
    }

    try
    {
        return await context.Request.ReadFromJsonAsync<T>(TicketingJson.Options, context.RequestAborted);
    }
    catch (JsonException)
    {
        return default;
    }
    catch (BadHttpRequestException)
    {
        return default;
    }
}

static async Task<TicketingOutcome<T>> WaitForCommandAsync<T>(
    Task<TicketingOutcome<T>> operation, TicketingOptions settings, ILogger logger) where T : class
{
    try
    {
        return await operation.WaitAsync(TimeSpan.FromMilliseconds(settings.ApiCommandTimeoutMs));
    }
    catch (TimeoutException)
    {
        _ = operation.ContinueWith(completed => logger.LogError(completed.Exception, "A command failed after its HTTP response timed out."),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return TicketingOutcome<T>.Failed(
            "COMMAND_OUTCOME_UNKNOWN", "The command may still complete. Retry with the same idempotency identity and identical input.");
    }
}

static int GetStatusCode(string reason) => reason switch
{
    "INVALID_REQUEST" => StatusCodes.Status400BadRequest,
    "NOT_FOUND" => StatusCodes.Status404NotFound,
    "PAYMENT_FAILED" => StatusCodes.Status402PaymentRequired,
    "COMMAND_OUTCOME_UNKNOWN" => StatusCodes.Status504GatewayTimeout,
    "INSUFFICIENT_INVENTORY" or "IDEMPOTENCY_KEY_REUSED" or "RESERVATION_EXPIRED" or "ALREADY_CONFIRMED" => StatusCodes.Status409Conflict,
    _ => throw new InvalidOperationException($"Unknown ticketing failure reason '{reason}'.")
};

public partial class Program { }
