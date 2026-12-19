using System.Text.Json;
using System.Text.Json.Serialization;

namespace TicketingApi;

public sealed record ReservationRequest(string? EventId, DateOnly Date, int Quantity);

public sealed record PaymentRequest(string? PaymentRequestId);

public sealed record ReservationResponse(
    string ReservationId,
    string EventId,
    DateOnly Date,
    int Quantity,
    IReadOnlyList<int> TicketNumbers,
    DateTimeOffset ExpiresAt,
    string Status);

public sealed record AvailabilityResponse(
    string EventId,
    DateOnly Date,
    int Capacity,
    int Sold,
    int Reserved,
    int Available);

public sealed record ApiError(string Reason, string Message);

public sealed record ApiResult(int StatusCode, object Body)
{
    public static ApiResult Error(int statusCode, string reason, string message) =>
        new(statusCode, new ApiError(reason, message));
}

public sealed class FixtureManifest
{
    public string Date { get; set; } = string.Empty;

    public List<FixtureSession> Sessions { get; set; } = [];
}

public sealed class FixtureSession
{
    public string EventId { get; set; } = string.Empty;

    public int Capacity { get; set; }
}

public static class TicketingJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}
