# Ticket Reservation API

This ASP.NET Core service implements the contract in `shared-spec/openapi.yaml` and initializes its test sessions from `shared-spec/test-fixtures.yaml`.

## Run locally

From the repository root:

```powershell
$env:DATABASE_PATH = "$env:TEMP\monolith-vs-events-api.db"
dotnet run --project api\api.csproj
```

The service listens on `http://localhost:5004` when launched with the included HTTP profile. The exact OpenAPI YAML contract is available at `/openapi.yaml`.

Use a new `DATABASE_PATH` for a clean fixture state. Existing database files retain reservations and idempotency records across restarts.

## Configuration

| Environment variable | Default | Description |
| --- | ---: | --- |
| `DATABASE_PATH` | User-local application data directory | Persistent SQLite database file |
| `RESERVATION_TTL_SECONDS` | `300` | Reservation lifetime; must be a positive integer |
| `API_COMMAND_TIMEOUT_MS` | `5000` | Synchronous command response deadline; must be a positive integer |

Invalid numeric settings or an invalid/mismatched fixture manifest prevent startup.
