using System.Globalization;
using Monolith.Application;

namespace Monolith;

public static class ReservationEndpoints
{
    public static WebApplication MapReservationEndpoints(this WebApplication app)
    {
        app.MapPost("/reservations", HandlePostReservationAsync)
            .WithName("CreateReservation")
            .WithSummary("Reserve tickets for an event session")
            .WithDescription("Atomically reserves all requested tickets; an identical retry replays the original response.")
            .Produces<ReservationResponse>(StatusCodes.Status201Created)
            .Produces<ApiError>(StatusCodes.Status400BadRequest)
            .Produces<ApiError>(StatusCodes.Status404NotFound)
            .Produces<ApiError>(StatusCodes.Status409Conflict)
            .Produces<ApiError>(StatusCodes.Status504GatewayTimeout);

        app.MapGet("/reservations/{reservationId}", HandleGetReservationAsync)
            .WithName("GetReservation")
            .WithSummary("Get a reservation")
            .WithDescription("Returns the current reservation state, including expiry.")
            .Produces<ReservationResponse>(StatusCodes.Status200OK)
            .Produces<ApiError>(StatusCodes.Status400BadRequest)
            .Produces<ApiError>(StatusCodes.Status404NotFound);

        app.MapPost("/reservations/{reservationId}/payments", HandlePostPaymentAsync)
            .WithName("PayReservation")
            .WithSummary("Simulate payment for a reservation")
            .WithDescription("Processes payment synchronously and replays identical payment retries.")
            .Produces<ReservationResponse>(StatusCodes.Status200OK)
            .Produces<ApiError>(StatusCodes.Status400BadRequest)
            .Produces<ApiError>(StatusCodes.Status402PaymentRequired)
            .Produces<ApiError>(StatusCodes.Status404NotFound)
            .Produces<ApiError>(StatusCodes.Status409Conflict)
            .Produces<ApiError>(StatusCodes.Status504GatewayTimeout);

        return app;
    }

    private static async Task<IResult> HandlePostReservationAsync(
        HttpContext context,
        ITicketingService service,
        TicketingOptions options,
        ILogger<Program> logger)
    {
        var key = context.Request.Headers["Idempotency-Key"].ToString();
        var request = await ApiEndpointResults.TryReadJsonAsync<ReservationRequest>(context);
        if (request is null)
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "The request body must be valid JSON.");
        }

        var operation = service.ReserveAsync(key, request);
        var outcome = await ApiEndpointResults.WaitForCommandAsync(operation, options, logger);
        return ApiEndpointResults.Write(outcome, StatusCodes.Status201Created);
    }

    private static async Task<IResult> HandleGetReservationAsync(
        string reservationId,
        ITicketingService service)
    {
        if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "reservationId must be a UUID.");
        }

        return ApiEndpointResults.Write(
            await service.GetReservationAsync(parsedId),
            StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandlePostPaymentAsync(
        HttpContext context,
        string reservationId,
        ITicketingService service,
        TicketingOptions options,
        ILogger<Program> logger)
    {
        if (!Guid.TryParseExact(reservationId, "D", out var parsedId))
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "reservationId must be a UUID.");
        }

        var request = await ApiEndpointResults.TryReadJsonAsync<PaymentRequest>(context);
        if (request is null)
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "The request body must be valid JSON.");
        }

        var latency = 0;
        var latencyText = context.Request.Query["latencyMs"].ToString();
        if (latencyText.Length > 0
            && (!int.TryParse(latencyText, NumberStyles.None, CultureInfo.InvariantCulture, out latency) || latency < 0))
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "latencyMs must be a non-negative integer.");
        }

        var simulateFailure = false;
        var failureText = context.Request.Query["simulateFailure"].ToString();
        if (failureText.Length > 0 && !bool.TryParse(failureText, out simulateFailure))
        {
            return ApiEndpointResults.Error("INVALID_REQUEST", "simulateFailure must be true or false.");
        }

        var operation = service.PayAsync(
            parsedId,
            request.PaymentRequestId ?? string.Empty,
            latency,
            simulateFailure);
        var outcome = await ApiEndpointResults.WaitForCommandAsync(operation, options, logger);
        return ApiEndpointResults.Write(outcome, StatusCodes.Status200OK);
    }
}
