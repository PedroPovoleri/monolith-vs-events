# Monolith Reservation API

This standalone ASP.NET Core service implements the shared contract in
`shared-spec/openapi.yaml`. It uses SQLite as its authoritative store for event
sessions, inventory, reservations, and durable idempotency records. The test
fixtures are loaded from `shared-spec/test-fixtures.yaml` at startup.

## Run locally

From the repository root:

```powershell
$env:DATABASE_PATH = "$env:TEMP\monolith.db"
dotnet run --project monolith\monolith.csproj
```

The service listens on `http://localhost:5004`. The shared OpenAPI YAML is
available at `/openapi.yaml`. Use a new `DATABASE_PATH` for clean fixture state;
existing database files retain reservations and idempotency records across
restarts.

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
