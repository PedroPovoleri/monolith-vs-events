# ADR-shared-004: Deterministic Test Fixtures

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The external suite must exercise both implementations against the same known event-session capacities. The shared API intentionally has no event-management or capacity-creation operations.

## Decision

- `shared-spec/test-fixtures.yaml` is the canonical fixture manifest. It defines a common date and stable event IDs with capacities.
- The test profile of each implementation loads these sessions with clean inventory when its test data store is initialized. Fixture data is not production event data.
- Fixture IDs, date, and capacities must match exactly between implementations. Each scenario uses a separate session so one scenario's reservations do not affect another.
- Tests requiring a clean state start with a fresh test data store; no reset endpoint is added to the public API.

## Consequences

- The API can expose observable behavior without adding event-management endpoints.
- The external suite can assert exact capacity and inventory results from the same manifest.
- Adding or changing fixtures requires updating `test-fixtures.yaml` and the scenarios that consume them.

## Alternatives Considered

- **Create events through a test-only API:** Rejected because it adds setup operations to the shared contract and creates another behavior that must be implemented identically.
- **Use separate fixture values for each implementation:** Rejected because it weakens comparability.
