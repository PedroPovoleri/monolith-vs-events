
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
- **Payment:** Payment is simulated. Each payment request can specify a response latency and deterministic success or failure; the simulation does not use a probabilistic failure rate.
- **Reservation idempotency:** `POST /reservations` requires an `Idempotency-Key`. Repeating the same key with the same payload replays the original HTTP response. Reusing the key with a different payload returns `409 IDEMPOTENCY_KEY_REUSED`.
- **Payment idempotency:** Repeating a payment with the same `paymentRequestId` replays the original HTTP response. A different payment request ID for an already confirmed reservation returns `409 ALREADY_CONFIRMED`.
- **Payment request identity:** A `paymentRequestId` is bound to the reservation and simulation parameters on its first use. Reusing it with different input returns `409 IDEMPOTENCY_KEY_REUSED`; retrying an identical failed payment replays its original `402`.
- **Failed payment:** A simulated `402 PAYMENT_FAILED` leaves the reservation in `reserved` state. The customer may retry with a new payment request ID before expiry.
- **Expired payment:** A payment attempt against an expired reservation returns `409 RESERVATION_EXPIRED` and never confirms the reservation.
- **API consistency:** Both implementations expose the same synchronous contract. Reservation creation returns `201` only after inventory has been reserved; see [ADR-shared-001](../docs/adr/ADR-shared-001-synchronous-api-contract.md).
- **Command timeout:** Both implementations use `API_COMMAND_TIMEOUT_MS` (default `5000`, minimum `1`). If a synchronous reservation or payment command has no result by that deadline, the API returns `504 COMMAND_OUTCOME_UNKNOWN`; the command may still complete. Retry only with the same idempotency identity and identical input. See [ADR-shared-002](../docs/adr/ADR-shared-002-command-timeout-and-idempotent-retry.md).
- **Expiry boundary:** A reservation expires at `expiresAt` (UTC); at or after that instant it cannot be paid and no longer consumes available inventory. Expiry is enforced atomically with reservation and payment state changes.

## Simulated Payment

The payment component is a testable simulation, not a real payment provider. Configuration must support:

- A configurable response latency per request (`latencyMs`).
- A deterministic failure switch per request (`simulateFailure`); no failure-rate setting is part of the shared contract.
- Idempotent payment requests, so repeating the same request does not charge or confirm an order twice.

## Reservation Expiration

Both implementations must use the same `RESERVATION_TTL_SECONDS` environment variable. Its default is `300` seconds, and its minimum accepted value is `1` second. Tests may set a short TTL (for example, `2` seconds) and use the returned `expiresAt` timestamp and reservation status endpoint to verify expiration without waiting several minutes. Invalid values must prevent the service from starting rather than silently falling back. Failed payments leave a reservation in `reserved` state until it expires or a later payment succeeds.

## Seeded Test Data

There is no event-management or capacity-creation API in the shared contract. Both implementations load the same deterministic test sessions in the test environment, as defined in [test-fixtures.yaml](test-fixtures.yaml); these fixtures are not production event data. Fixture event IDs, dates, and capacities are part of the contract and must be identical across implementations. Each scenario uses its own session to avoid state changes from one scenario affecting another.

The API exposes reservation state and session availability so the test suite can verify outcomes directly. Availability counts must satisfy `capacity = sold + reserved + available`.

The shared decisions are recorded in [docs/adr/](../docs/adr/): idempotent retries and command timeouts, reservation expiry and payment simulation, seeded test fixtures, and the synchronous API contract.