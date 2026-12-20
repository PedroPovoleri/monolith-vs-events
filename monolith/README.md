# Monolith Reservation API

This standalone ASP.NET Core service implements the ticket reservation API
using SQLite as its authoritative store for event sessions, inventory,
reservations, and durable idempotency records. The API contract in
`shared-spec/openapi.yaml` is retained as a test/documentation artifact and is
not served by the application. Runtime OpenAPI JSON is generated from the
Minimal API endpoints. Fixtures are loaded from
`shared-spec/test-fixtures.yaml` at startup.

## Run locally

From the repository root:

```powershell
$env:DATABASE_PATH = "$env:TEMP\monolith.db"
dotnet run --project monolith\monolith.csproj
```

The included `monolith` launch profile listens on `http://localhost:54764`.
The generated OpenAPI document is available at `/openapi/v1.json`. Use a new
`DATABASE_PATH` for clean fixture state; existing database files retain
reservations and idempotency records across restarts.

## Architecture

The Minimal API endpoints call `ITicketingService`, which depends on the
monolith-local `ITicketingStorage` port. `SqliteTicketingStorage` implements
that port and persists session inventory, reservations, payment outcomes, and
idempotency records in SQLite. Application, API, and SQLite adapter code live
in this single project; it has no dependency on a separate shared project.

## Tests

Run the monolith HTTP contract and concurrency tests from the repository root:

```powershell
dotnet test monolith\tests\Monolith.Tests\Monolith.Tests.csproj
```

The tests start isolated service processes with temporary SQLite databases and
exercise the shared fixture, API, retry, timeout, expiration, and inventory
concurrency scenarios.

## Configuration

| Environment variable | Default | Description |
| --- | ---: | --- |
| `DATABASE_PATH` | User-local application data directory | Persistent SQLite database file |
| `RESERVATION_TTL_SECONDS` | `300` | Reservation lifetime; must be a positive integer |
| `API_COMMAND_TIMEOUT_MS` | `5000` | Synchronous command response deadline; must be a positive integer |
