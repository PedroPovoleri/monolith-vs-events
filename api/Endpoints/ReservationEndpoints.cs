using System.Globalization;

namespace TicketingApi;

public static class ReservationEndpoints
{
    public static WebApplication MapReservationEndpoints(this WebApplication app)
    {
        app.MapPost("/reservations", HandlePostReservationAsync);
        app.MapGet("/reservations/{reservationId}", HandleGetReservationAsync);
        app.MapPost("/reservations/{reservationId}/payments", HandlePostPaymentAsync);
        return app;
    }

    private static async Task<IResult> HandlePostReservationAsync(
        HttpContext context,
        TicketingStore store,
        TicketingOptions options,
        ILogger<Program> logger)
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

        if (string.IsNullOrWhiteSpace(request.EventId) || request.Date == default || request.Quantity < 1)
        {
            return Write(ApiResult.Error(400, "INVALID_REQUEST", "eventId, date, and a positive quantity are required."));
        }

        var operation = store.ReserveAsync(key!, request);
        return Write(await WaitForCommandAsync(context, operation, options, logger));
    }

    private static async Task<IResult> HandleGetReservationAsync(string reservationId, TicketingStore store)
    {
        if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
        {
            return Write(ApiResult.Error(400, "INVALID_REQUEST", "reservationId must be a UUID."));
        }

        return Write(await store.GetReservationAsync(parsedId));
    }

    private static async Task<IResult> HandlePostPaymentAsync(
        HttpContext context,
        string reservationId,
        TicketingStore store,
        TicketingOptions options,
        ILogger<Program> logger)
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

        if (string.IsNullOrWhiteSpace(request.PaymentRequestId) || request.PaymentRequestId.Length > 255)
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

        var operation = store.PayAsync(parsedId, request.PaymentRequestId, latency, simulateFailure);
        return Write(await WaitForCommandAsync(context, operation, options, logger));
    }

    private static bool TryGetIdempotencyKey(HttpContext context, out string? key, out ApiResult? error)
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

    private static async Task<T?> TryReadJsonAsync<T>(HttpContext context)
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

    private static async Task<ApiResult> WaitForCommandAsync(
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

    private static IResult Write(ApiResult result) =>
        Results.Json(result.Body, TicketingJson.Options, statusCode: result.StatusCode);
}
