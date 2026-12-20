# Event-Driven Reservation API

This ASP.NET Core service implements the shared ticket-reservation contract using SQLite-backed, ordered event streams. The event stream is authoritative; session state is rebuilt by replaying its events. A transaction appends each event and its outbox message together, and stream revisions establish the ordering boundary. Per-session gates serialize local command handling, while SQLite write transactions protect stream revisions and inventory decisions across concurrent requests.

## Run locally

From the repository root:

```powershell
$env:DATABASE_PATH = "$env:TEMP\events.db"
dotnet run --project event-driven\event-driven\event-driven.csproj
```

The `http` launch profile listens on `http://localhost:5066`. Runtime OpenAPI JSON is available at `/openapi/v1.json` in Development. The canonical fixtures in `shared-spec/test-fixtures.yaml` are copied to the application output and initialized on startup. Reuse an existing database to retain event streams and idempotency records, or use a new `DATABASE_PATH` for a clean fixture state.

## Event and outbox flow

- Reservation and payment outcomes append immutable events to the stream identified by event ID and session date.
- Event append, revision increment, idempotency outcome, and outbox enqueue are committed atomically. Duplicate deliveries/retries are handled by durable idempotency records.
- The API waits for the committed command outcome and returns the shared synchronous status/body contract. `API_COMMAND_TIMEOUT_MS` only bounds the HTTP wait; it does not cancel a command already being processed.
- The outbox dispatcher publishes pending records and marks them after publishing, providing at-least-once delivery. `LoggingEventPublisher` is the included transport adapter because the ADR deliberately leaves broker selection open; replace it with a broker publisher without changing event-stream or API semantics.
- Reservation and availability reads replay authoritative stream events and enforce expiry before returning, so they do not depend on a lagging projection.

## Configuration

| Environment variable | Default | Description |
| --- | ---: | --- |
| `DATABASE_PATH` | User-local application data directory, or a temporary directory when unavailable | Persistent SQLite database file |
| `RESERVATION_TTL_SECONDS` | `300` | Reservation lifetime; must be a positive integer |
| `API_COMMAND_TIMEOUT_MS` | `5000` | Synchronous command response deadline; must be a positive integer |

See `docs/adr/ADR-event-006-ordered-session-command-processing.md` and the shared ADRs for ordering, idempotency, expiry, fixture, and API requirements. The event project is included in `monolith-vs-events.slnx` alongside the monolith for contract comparison.
