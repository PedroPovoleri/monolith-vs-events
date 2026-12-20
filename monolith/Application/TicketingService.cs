namespace Monolith.Application;

public sealed class TicketingService(ITicketingStorage storage) : ITicketingService
{
    public Task<TicketingOutcome<ReservationResponse>> ReserveAsync(
        string idempotencyKey,
        ReservationRequest request)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        {
            return Task.FromResult(TicketingOutcome<ReservationResponse>.Failed(
                "INVALID_REQUEST",
                "Idempotency-Key is required and must contain at most 255 characters."));
        }

        if (string.IsNullOrWhiteSpace(request.EventId) || request.Date == default || request.Quantity < 1)
        {
            return Task.FromResult(TicketingOutcome<ReservationResponse>.Failed(
                "INVALID_REQUEST",
                "eventId, date, and a positive quantity are required."));
        }

        return storage.ReserveAsync(idempotencyKey, request);
    }

    public Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId) =>
        storage.GetReservationAsync(reservationId);

    public Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date)
    {
        if (string.IsNullOrWhiteSpace(eventId) || date == default)
        {
            return Task.FromResult(TicketingOutcome<AvailabilityResponse>.Failed(
                "INVALID_REQUEST",
                "eventId and a valid session date are required."));
        }

        return storage.GetAvailabilityAsync(eventId, date);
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
                "INVALID_REQUEST",
                "paymentRequestId must contain between 1 and 255 characters and latencyMs must be non-negative."));
        }

        return storage.PayAsync(reservationId, paymentRequestId, latencyMs, simulateFailure);
    }
}
