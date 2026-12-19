using System.Globalization;
using Monolith;

var builder = WebApplication.CreateBuilder(args);

var options = TicketingOptions.FromEnvironment();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<TicketingStore>();

var app = builder.Build();
var store = app.Services.GetRequiredService<TicketingStore>();
await store.InitializeAsync(Path.Combine(AppContext.BaseDirectory, "test-fixtures.yaml"));

app.MapGet("/openapi.yaml", async () =>
{
    var specification = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "openapi.yaml"));
    return Results.Text(specification, "application/yaml");
});

app.MapPost("/reservations", async (HttpContext context) =>
{
    if (!TryGetIdempotencyKey(context, out var key, out var keyError))
    {
        return Write(keyError!);
    }

    var request = await TryReadJsonAsync<ReservationRequest>(context);
    if (request is null)
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "The request body must be valid JSON."));
    }

    if (string.IsNullOrWhiteSpace(request!.EventId) || request.Date == default || request.Quantity < 1)
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "eventId, date, and a positive quantity are required."));
    }

    var operation = Task.Run(() => store.ReserveAsync(key!, request));
    return Write(await WaitForCommandAsync(context, operation, options, app.Logger));
});

app.MapGet("/reservations/{reservationId}", async (string reservationId) =>
{
    if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "reservationId must be a UUID."));
    }

    return Write(await store.GetReservationAsync(parsedId));
});

app.MapGet("/events/{eventId}/sessions/{date}/availability", async (string eventId, string date) =>
{
    if (string.IsNullOrWhiteSpace(eventId)
        || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sessionDate))
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "eventId and a valid yyyy-MM-dd date are required."));
    }

    return Write(await store.GetAvailabilityAsync(eventId, sessionDate));
});

app.MapPost("/reservations/{reservationId}/payments", async (HttpContext context, string reservationId) =>
{
    if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "reservationId must be a UUID."));
    }

    var request = await TryReadJsonAsync<PaymentRequest>(context);
    if (request is null)
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "The request body must be valid JSON."));
    }

    if (string.IsNullOrWhiteSpace(request!.PaymentRequestId) || request.PaymentRequestId.Length > 255)
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "paymentRequestId must contain between 1 and 255 characters."));
    }

    var latency = 0;
    var latencyText = context.Request.Query["latencyMs"].ToString();
    if (latencyText.Length > 0
        && (!int.TryParse(latencyText, NumberStyles.None, CultureInfo.InvariantCulture, out latency) || latency < 0))
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "latencyMs must be a non-negative integer."));
    }

    var simulateFailure = false;
    var failureText = context.Request.Query["simulateFailure"].ToString();
    if (failureText.Length > 0 && !bool.TryParse(failureText, out simulateFailure))
    {
        return Write(ApiResult.Error(400, "INVALID_REQUEST", "simulateFailure must be true or false."));
    }

    var operation = Task.Run(() => store.PayAsync(parsedId, request.PaymentRequestId, latency, simulateFailure));
    return Write(await WaitForCommandAsync(context, operation, options, app.Logger));
});

app.Run();

static bool TryGetIdempotencyKey(HttpContext context, out string? key, out ApiResult? error)
{
    key = context.Request.Headers["Idempotency-Key"].ToString();
    error = null;
    if (string.IsNullOrWhiteSpace(key) || key.Length > 255)
    {
        error = ApiResult.Error(400, "INVALID_REQUEST", "Idempotency-Key is required and must contain at most 255 characters.");
        return false;
    }

    return true;
}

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
    catch (System.Text.Json.JsonException)
    {
        return default;
    }
    catch (BadHttpRequestException)
    {
        return default;
    }
}

static async Task<ApiResult> WaitForCommandAsync(
    HttpContext context,
    Task<ApiResult> operation,
    TicketingOptions options,
    ILogger logger)
{
    try
    {
        return await operation.WaitAsync(TimeSpan.FromMilliseconds(options.ApiCommandTimeoutMs));
    }
    catch (TimeoutException)
    {
        _ = operation.ContinueWith(
            completed => logger.LogError(completed.Exception, "A command failed after its HTTP response timed out."),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return ApiResult.Error(504, "COMMAND_OUTCOME_UNKNOWN", "The command may still complete. Retry with the same idempotency identity and identical input.");
    }
}

static IResult Write(ApiResult result) =>
    Results.Json(result.Body, TicketingJson.Options, statusCode: result.StatusCode);

public partial class Program { }
