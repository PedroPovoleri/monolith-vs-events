# ADR-shared-005: Hexagonal Storage Ports and Adapters

- **Status:** Accepted
- **Date:** 2026-12-19

## Context

The monolith currently combines reservation and payment use cases, SQLite
commands, schema initialization, fixture loading, and in-process payment
coordination in `TicketingStore`. This couples application behavior to one
persistence technology and makes it harder to test the use cases independently.

The event-driven design has a different authoritative persistence model:
ordered event streams, durable command identities, and projections, as defined
in [ADR-event-006](ADR-event-006-ordered-session-command-processing.md). A
shared concrete CRUD store would either constrain that model or obscure the
monolith's transactional guarantees. Both implementations still need to satisfy
the public contract in [ADR-shared-001](ADR-shared-001-synchronous-api-contract.md)
and the retry semantics in
[ADR-shared-002](ADR-shared-002-command-timeout-and-idempotent-retry.md).

## Decision

- Organize each implementation around a hexagonal boundary:
  - HTTP endpoints are inbound adapters and call application services.
  - Application services own use-case orchestration and depend on outbound
    ports declared in the application/core layer.
  - Infrastructure adapters implement those ports and own database, broker,
    event-store, and projection technology details.
  - The composition root wires application services to the implementation's
    adapters through dependency injection.
- Keep each implementation self-contained: application ports and services are
  implementation-local and do not require a shared project or shared concrete
  persistence dependency. The monolith keeps these layers in its own project;
  a future event-driven implementation will define its own event-stream port
  and adapter.
- Keep ports focused on ticketing capabilities and consistency guarantees,
  such as reserving inventory atomically, recording payment outcomes
  idempotently, reading reservation state, and reading availability. Do not
  expose SQL connections, database entities, broker messages, or vendor-specific
  types through the ports.
- Keep persistence adapters implementation-specific:
  - The monolith adapter uses a relational database. Its reservation and payment
    operations commit inventory, reservation state, and durable idempotency
    records atomically, as required by
    [ADR-monolith-005](ADR-monolith-005-transactional-inventory.md).
  - The event-driven adapter persists commands and events to the ordered
    per-session event stream and maintains any projections needed for reads,
    following ADR-event-006. It must preserve command correlation, deduplication,
    and read consistency at the API boundary.
- Share application contracts only where both implementations have the same
  observable semantics. Do not force event-stream operations into a CRUD
  repository abstraction or make the monolith depend on a message broker.
- Move fixture loading behind test/bootstrap infrastructure. The canonical
  fixture manifest remains `shared-spec/test-fixtures.yaml`; fixture setup is
  not exposed as a public API or treated as production event data.
- Preserve the shared HTTP routes, schemas, statuses, error reasons, expiry,
  and idempotency behavior. Storage refactoring must not change the public
  contract.

## Consequences

- Application services can be tested using in-memory or fake port
  implementations without starting SQLite or an event store.
- Adapter contract and integration tests must verify durable idempotency,
  transaction boundaries, inventory invariants, expiry behavior, and read
  consistency against each real adapter.
- The monolith's transaction remains the linearization point for reservation
  and payment. The event-driven implementation's committed stream revision
  remains its consistency boundary.
- The refactor introduces explicit ports, adapters, and composition-root
  wiring. The two implementations may have different persistence interfaces
  where their consistency models differ.

## Alternatives Considered

- **Share one concrete storage implementation between both services:** Rejected
  because it would couple the comparison to one persistence model and conflict
  with the event-driven authoritative event stream.
- **Use a generic CRUD repository for both implementations:** Rejected because
  it does not express transactional reservation semantics or ordered,
  revision-checked event appends.
- **Keep storage access directly inside each service:** Rejected because it
  keeps application behavior coupled to infrastructure and makes isolated
  testing and storage replacement harder.
