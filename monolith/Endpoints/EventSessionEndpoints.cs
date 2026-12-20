using System.Globalization;
using Monolith.Application;

namespace Monolith;

public static class EventSessionEndpoints
{
    public static WebApplication MapEventSessionEndpoints(this WebApplication app)
    {
        app.MapGet("/events/{eventId}/sessions/{date}/availability", HandleGetAvailabilityAsync)
            .WithName("GetSessionAvailability")
            .WithSummary("Get event session availability")
            .WithDescription("Returns ticket capacity and current sold, reserved, and available counts.")
            .Produces<AvailabilityResponse>(StatusCodes.Status200OK)
            .Produces<ApiError>(StatusCodes.Status400BadRequest)
            .Produces<ApiError>(StatusCodes.Status404NotFound);
        return app;
    }

    private static async Task<IResult> HandleGetAvailabilityAsync(
        string eventId,
        string date,
        ITicketingService service)
    {
        if (string.IsNullOrWhiteSpace(eventId)
            || !DateOnly.TryParseExact(
                date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var sessionDate))
        {
            return ApiEndpointResults.Error(
                "INVALID_REQUEST",
                "eventId and a valid yyyy-MM-dd date are required.");
        }

        return ApiEndpointResults.Write(
            await service.GetAvailabilityAsync(eventId, sessionDate),
            StatusCodes.Status200OK);
    }
}
