using Monolith.Application;

namespace Monolith;

internal static class ApiEndpointResults
{
    public static IResult Write<T>(TicketingOutcome<T> outcome, int successStatusCode)
        where T : class =>
        outcome.Succeeded
            ? Results.Json(outcome.Value, TicketingJson.Options, statusCode: successStatusCode)
            : Error(outcome.Failure!.Reason, outcome.Failure.Message);

    public static IResult Error(string reason, string message) =>
        Results.Json(
            new ApiError(reason, message),
            TicketingJson.Options,
            statusCode: GetStatusCode(reason));

    public static async Task<T?> TryReadJsonAsync<T>(HttpContext context)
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

    public static async Task<TicketingOutcome<T>> WaitForCommandAsync<T>(
        Task<TicketingOutcome<T>> operation,
        TicketingOptions options,
        ILogger logger)
        where T : class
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

            return TicketingOutcome<T>.Failed(
                "COMMAND_OUTCOME_UNKNOWN",
                "The command may still complete. Retry with the same idempotency identity and identical input.");
        }
    }

    private static int GetStatusCode(string reason) =>
        reason switch
        {
            "INVALID_REQUEST" => StatusCodes.Status400BadRequest,
            "NOT_FOUND" => StatusCodes.Status404NotFound,
            "PAYMENT_FAILED" => StatusCodes.Status402PaymentRequired,
            "COMMAND_OUTCOME_UNKNOWN" => StatusCodes.Status504GatewayTimeout,
            "INSUFFICIENT_INVENTORY" or
            "IDEMPOTENCY_KEY_REUSED" or
            "RESERVATION_EXPIRED" or
            "ALREADY_CONFIRMED" => StatusCodes.Status409Conflict,
            _ => throw new InvalidOperationException($"Unknown ticketing failure reason '{reason}'.")
        };
}
