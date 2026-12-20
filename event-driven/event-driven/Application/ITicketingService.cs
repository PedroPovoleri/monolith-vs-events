namespace EventDriven.Application;

public interface ITicketingService
{
    Task<TicketingOutcome<ReservationResponse>> ReserveAsync(string idempotencyKey, ReservationRequest request);
    Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId);
    Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date);
    Task<TicketingOutcome<ReservationResponse>> PayAsync(Guid reservationId, string paymentRequestId, int latencyMs, bool simulateFailure);
}

public interface IEventTicketingStore
{
    Task InitializeAsync(string fixturePath);
    Task<TicketingOutcome<ReservationResponse>> ReserveAsync(string idempotencyKey, ReservationRequest request);
    Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId);
    Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date);
    Task<TicketingOutcome<ReservationResponse>> PayAsync(Guid reservationId, string paymentRequestId, int latencyMs, bool simulateFailure);
}

public sealed class TicketingService(IEventTicketingStore store) : ITicketingService
{
    public Task<TicketingOutcome<ReservationResponse>> ReserveAsync(string idempotencyKey, ReservationRequest request)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        {
            return Task.FromResult(TicketingOutcome<ReservationResponse>.Failed(
                "INVALID_REQUEST", "Idempotency-Key is required and must contain at most 255 characters."));
        }

        if (string.IsNullOrWhiteSpace(request.EventId) || request.Date == default || request.Quantity < 1)
        {
            return Task.FromResult(TicketingOutcome<ReservationResponse>.Failed(
                "INVALID_REQUEST", "eventId, date, and a positive quantity are required."));
        }

        return store.ReserveAsync(idempotencyKey, request);
    }

    public Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId) =>
        store.GetReservationAsync(reservationId);

    public Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date)
    {
        if (string.IsNullOrWhiteSpace(eventId) || date == default)
        {
            return Task.FromResult(TicketingOutcome<AvailabilityResponse>.Failed(
                "INVALID_REQUEST", "eventId and a valid session date are required."));
        }

        return store.GetAvailabilityAsync(eventId, date);
    }

    public Task<TicketingOutcome<ReservationResponse>> PayAsync(
        Guid reservationId,
        string paymentRequestId,
        int latencyMs,
        bool simulateFailure)
    {
        if (string.IsNullOrWhiteSpace(paymentRequestId) || paymentRequestId.Length > 255 || latencyMs < 0)
        {
            return Task.FromResult(TicketingOutcome<ReservationResponse>.Failed(
                "INVALID_REQUEST", "paymentRequestId must contain between 1 and 255 characters and latencyMs must be non-negative."));
        }

        return store.PayAsync(reservationId, paymentRequestId, latencyMs, simulateFailure);
    }
}
