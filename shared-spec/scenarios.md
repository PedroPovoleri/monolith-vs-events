# Test Scenarios

All scenarios use the seeded sessions in [test-fixtures.yaml](test-fixtures.yaml). Run each scenario against a fresh service instance or an otherwise isolated data store. Reservation requests use a unique `Idempotency-Key` unless the scenario explicitly tests a retry. Expiration scenarios require the service to be started with `RESERVATION_TTL_SECONDS=2`; other scenarios should use the default TTL.

## Successful Reservation and Payment

- **Given** the `reservation-success` session has 5 available tickets
- **When** a customer reserves 2 tickets and submits a successful payment
- **Then** reservation creation returns `201` with 2 unique ticket numbers and status `reserved`
- **And** payment returns `200` with the same reservation in status `confirmed`
- **And** availability reports 2 sold, 0 reserved, and 3 available.

## Insufficient Inventory

- **Given** the `insufficient-inventory` session has a capacity of 2, with 1 ticket already reserved
- **When** another customer requests 2 tickets
- **Then** the request returns `409 INSUFFICIENT_INVENTORY`
- **And** the existing reservation remains unchanged
- **And** availability reports 0 sold, 1 reserved, and 1 available.

## Atomic Multi-Ticket Reservation

- **Given** the `atomicity` session has 2 available tickets
- **When** a customer requests 3 tickets
- **Then** the request fails as a whole
- **And** no ticket is reserved, sold, or removed from availability.

## Reservation Idempotency

- **Given** the `reservation-idempotency` session has 2 available tickets
- **When** the same reservation request is submitted twice with the same `Idempotency-Key`
- **Then** both responses have the same status and body, including `reservationId` and ticket numbers
- **And** availability reflects only one reservation
- **When** that key is reused with a different payload
- **Then** the request returns `409 IDEMPOTENCY_KEY_REUSED`.

## Failed Payment and Retry

- **Given** a customer has a reservation in the `payment-failure` session
- **When** payment is submitted with `simulateFailure=true`
- **Then** payment returns `402 PAYMENT_FAILED`
- **And** `GET /reservations/{reservationId}` reports status `reserved`
- **And** the tickets remain reserved and unavailable to other customers
- **When** payment is retried before expiry with a new `paymentRequestId` and `simulateFailure=false`
- **Then** payment returns `200` and the reservation becomes `confirmed`.

## Payment Idempotency

- **Given** a reservation in the `payment-retry` session has been successfully paid
- **When** the identical payment request is repeated with the same `paymentRequestId`
- **Then** the service replays the original `200` response with the same confirmed reservation
- **And** exactly one confirmation is recorded
- **When** another payment request ID is used for that confirmed reservation
- **Then** the service returns `409 ALREADY_CONFIRMED`.

## Payment Command Timeout and Retry

- **Given** `API_COMMAND_TIMEOUT_MS` is set to `50` before starting the service
- **And** a customer has a reservation in the `payment-timeout` session
- **When** payment is submitted with `latencyMs=100`, `simulateFailure=false`, and a unique `paymentRequestId`
- **Then** the request returns `504 COMMAND_OUTCOME_UNKNOWN`
- **And** the payment command may still complete after the HTTP response
- **When** the reservation becomes `confirmed` and the identical payment request is retried
- **Then** the service returns `200` with the original confirmed reservation
- **And** the tickets are counted as sold exactly once.

## Payment After Expiration

- **Given** a reservation in the `payment-expired` session has expired
- **When** a payment request is submitted
- **Then** payment returns `409 RESERVATION_EXPIRED`
- **And** the reservation remains `expired`, is not confirmed, and its tickets are available again.

## Race for the Last Ticket

- **Given** the `last-ticket` session has exactly 1 available ticket
- **When** 2 distinct reservation requests are submitted concurrently for 1 ticket each
- **Then** exactly 1 request returns `201` and exactly 1 returns `409`
- **And** availability reports 1 reserved and 0 available.

## Concurrent Load: 1,000 Requests for 10 Tickets

- **Given** the `concurrency-1000-for-10` session has exactly 10 available tickets
- **When** 1,000 concurrent requests each try to reserve 1 ticket using distinct idempotency keys
- **Then** exactly 10 requests return `201` and 990 return `409 INSUFFICIENT_INVENTORY`
- **And** the 10 successful reservations have distinct ticket numbers
- **And** availability reports capacity 10, sold 0, reserved 10, and available 0
- **And** no invariant is violated.

## Reservation Expiration

- **Given** `RESERVATION_TTL_SECONDS` is set to `2` before starting the service
- **And** a customer reserves a ticket in the `expiration` session
- **When** the reservation's `expiresAt` time passes
- **Then** `GET /reservations/{reservationId}` reports status `expired`
- **And** availability reports the ticket as available again.
