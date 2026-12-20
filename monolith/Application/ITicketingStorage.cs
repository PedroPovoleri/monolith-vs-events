namespace Monolith.Application;

public interface ITicketingStorage
{
    Task<TicketingOutcome<ReservationResponse>> ReserveAsync(
        string idempotencyKey,
        ReservationRequest request);

    Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId);

    Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date);

    Task<TicketingOutcome<ReservationResponse>> PayAsync(
        Guid reservationId,
        string paymentRequestId,
        int latencyMs,
        bool simulateFailure);
}
