
# Overall

## Purpose

The system allows customers to purchase or reserve event tickets by selecting an event, date, and quantity. It must provide a simple, predictable booking experience while preventing overselling.

- Each event has a limited number of available tickets.
- Customers may purchase any quantity within the event's availability.
- The total number of tickets sold cannot exceed the event's capacity.
- Every ticket is uniquely numbered.

## Booking Flow

Each purchase follows this flow:

1. **Reserve** - The customer selects an event session and quantity. The system atomically reserves the requested tickets.
2. **Pay** - The customer submits payment against the reservation.
3. **Confirm** - Successful payment changes the reservation to a confirmed purchase.

If the reservation is not paid before it expires, the reservation becomes expired and all of its tickets return to the available inventory.

## Rules and Decisions

- **Event identity:** An event session is identified by the combination of event and date.
- **Ticket numbering:** Ticket numbers are assigned by the system, not selected by the customer.
- **Atomic purchase:** An order for multiple tickets is either fulfilled completely or rejected completely.
- **Availability:** Both sold and reserved tickets count against event capacity.
- **Payment:** Payment is simulated. Its latency and failure behavior are configurable for testing.

## Simulated Payment

The payment component is a testable simulation, not a real payment provider. Configuration must support:

- A configurable response latency.
- A configurable failure mode or failure rate.
- Idempotent payment requests, so repeating the same request does not charge or confirm an order twice.