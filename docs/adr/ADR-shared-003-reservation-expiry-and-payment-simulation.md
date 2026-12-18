# ADR-shared-003: Reservation Expiry and Payment Simulation

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The shared test suite needs deterministic reservation lifecycle and payment outcomes. It must be possible to test expiration without waiting several minutes or depending on probabilistic failures.

## Decision

- Both implementations use `RESERVATION_TTL_SECONDS`, default `300` seconds and minimum `1`. Invalid values prevent startup.
- `expiresAt` is an absolute UTC timestamp set when the reservation is created. At or after that instant, the reservation is expired, cannot be paid, and no longer consumes capacity.
- Expiration, inventory release, and payment confirmation must be mutually exclusive state transitions. A confirmed reservation never expires or returns tickets to inventory.
- A simulated failed payment returns `402 PAYMENT_FAILED` and leaves the reservation `reserved`; another payment request may succeed before expiry.
- Payment behavior is controlled per request by `latencyMs` and deterministic `simulateFailure`. There is no probabilistic failure rate in the shared contract.

## Consequences

- Tests can set a short common TTL and inspect `expiresAt`, reservation status, and availability.
- Expiration must be enforced by reads and commands even if background cleanup is delayed.
- The OpenAPI response schemas and the shared scenarios remain independent of implementation-specific scheduling or storage.

## Alternatives Considered

- **Use a probabilistic payment failure rate:** Rejected because it makes shared scenarios flaky and harder to reproduce.
- **Expire only when a background cleanup job runs:** Rejected because the observable expiry boundary would vary with scheduler timing.
