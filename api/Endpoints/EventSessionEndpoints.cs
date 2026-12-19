using System.Globalization;

namespace TicketingApi;

public static class EventSessionEndpoints
{
    public static WebApplication MapEventSessionEndpoints(this WebApplication app)
    {
        app.MapGet("/events/{eventId}/sessions/{date}/availability", HandleGetAvailabilityAsync);
        return app;
    }

    private static async Task<IResult> HandleGetAvailabilityAsync(
        string eventId,
        string date,
        TicketingStore store)
    {
        if (string.IsNullOrWhiteSpace(eventId)
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sessionDate))
        {
            return Results.Json(
                new ApiError("INVALID_REQUEST", "eventId and a valid yyyy-MM-dd date are required."),
                TicketingJson.Options,
                statusCode: 400);
        }

        var result = await store.GetAvailabilityAsync(eventId, sessionDate);
        return Results.Json(result.Body, TicketingJson.Options, statusCode: result.StatusCode);
    }
}
