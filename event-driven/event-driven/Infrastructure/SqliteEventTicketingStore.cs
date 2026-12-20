using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EventDriven.Application;
using Microsoft.Data.Sqlite;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace EventDriven.Infrastructure;

public sealed class SqliteEventTicketingStore : IEventTicketingStore
{
    private readonly TicketingOptions _options;
    private readonly ILogger<SqliteEventTicketingStore> _logger;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _databaseGate = new(1, 1);
    private readonly Dictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);
    private readonly Dictionary<PaymentKey, PendingPayment> _pendingPayments = [];

    public SqliteEventTicketingStore(TicketingOptions options, ILogger<SqliteEventTicketingStore> logger)
    {
        _options = options;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10
        }.ToString();
    }

    public async Task InitializeAsync(string fixturePath)
    {
        var fixtureText = await File.ReadAllTextAsync(fixturePath);
        FixtureManifest fixtures;
        try
        {
            fixtures = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build()
                .Deserialize<FixtureManifest>(fixtureText)
                ?? throw new InvalidDataException("The test fixture manifest is empty.");
        }
        catch (YamlDotNet.Core.YamlException exception)
        {
            throw new InvalidDataException("The test fixture manifest is not valid YAML.", exception);
        }

        if (!DateOnly.TryParseExact(fixtures.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fixtureDate)
            || fixtures.Sessions is null
            || fixtures.Sessions.Count == 0
            || fixtures.Sessions.Any(session => string.IsNullOrWhiteSpace(session.EventId) || session.Capacity < 1)
            || fixtures.Sessions.Select(session => session.EventId).Distinct(StringComparer.Ordinal).Count() != fixtures.Sessions.Count)
        {
            throw new InvalidDataException("The test fixture manifest contains an invalid date, session, or capacity.");
        }

        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using (var schema = connection.CreateCommand())
            {
                schema.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE IF NOT EXISTS EventStreams (
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        capacity INTEGER NOT NULL CHECK (capacity > 0),
                        revision INTEGER NOT NULL DEFAULT 0,
                        PRIMARY KEY (event_id, session_date)
                    );
                    CREATE TABLE IF NOT EXISTS DomainEvents (
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        revision INTEGER NOT NULL,
                        event_type TEXT NOT NULL,
                        payload TEXT NOT NULL,
                        occurred_at TEXT NOT NULL,
                        PRIMARY KEY (event_id, session_date, revision),
                        FOREIGN KEY (event_id, session_date) REFERENCES EventStreams(event_id, session_date)
                    );
                    CREATE TABLE IF NOT EXISTS ReservationIndex (
                        reservation_id TEXT PRIMARY KEY,
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        FOREIGN KEY (event_id, session_date) REFERENCES EventStreams(event_id, session_date)
                    );
                    CREATE TABLE IF NOT EXISTS ReservationIdempotency (
                        idempotency_key TEXT PRIMARY KEY,
                        request_hash TEXT NOT NULL,
                        response_status INTEGER NOT NULL,
                        response_json TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS PaymentRequests (
                        reservation_id TEXT NOT NULL,
                        payment_request_id TEXT NOT NULL,
                        request_hash TEXT NOT NULL,
                        state TEXT NOT NULL CHECK (state IN ('processing', 'completed')),
                        response_status INTEGER NULL,
                        response_json TEXT NULL,
                        latency_ms INTEGER NOT NULL,
                        simulate_failure INTEGER NOT NULL,
                        PRIMARY KEY (reservation_id, payment_request_id)
                    );
                    CREATE TABLE IF NOT EXISTS OutboxMessages (
                        message_id INTEGER PRIMARY KEY AUTOINCREMENT,
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        revision INTEGER NOT NULL,
                        event_type TEXT NOT NULL,
                        payload TEXT NOT NULL,
                        occurred_at TEXT NOT NULL,
                        published_at TEXT NULL,
                        UNIQUE (event_id, session_date, revision),
                        FOREIGN KEY (event_id, session_date, revision)
                            REFERENCES DomainEvents(event_id, session_date, revision)
                    );
                    CREATE INDEX IF NOT EXISTS IX_OutboxMessages_Pending
                        ON OutboxMessages(published_at, message_id);
                    CREATE INDEX IF NOT EXISTS IX_DomainEvents_Reservation
                        ON DomainEvents(event_type, event_id, session_date);
                    """;
                schema.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var fixture in fixtures.Sessions)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO EventStreams (event_id, session_date, capacity, revision)
                    VALUES ($event, $date, $capacity, 0)
                    ON CONFLICT(event_id, session_date) DO NOTHING;
                    """;
                command.Parameters.AddWithValue("$event", fixture.EventId);
                command.Parameters.AddWithValue("$date", FormatDate(fixtureDate));
                command.Parameters.AddWithValue("$capacity", fixture.Capacity);
                command.ExecuteNonQuery();

                using var capacityCheck = connection.CreateCommand();
                capacityCheck.Transaction = transaction;
                capacityCheck.CommandText = "SELECT capacity FROM EventStreams WHERE event_id = $event AND session_date = $date;";
                capacityCheck.Parameters.AddWithValue("$event", fixture.EventId);
                capacityCheck.Parameters.AddWithValue("$date", FormatDate(fixtureDate));
                if (Convert.ToInt32(capacityCheck.ExecuteScalar(), CultureInfo.InvariantCulture) != fixture.Capacity)
                {
                    throw new InvalidDataException($"Configured capacity for event session '{fixture.EventId}' does not match the persisted stream.");
                }
            }

            transaction.Commit();
        }
        finally
        {
            _databaseGate.Release();
        }

        await ResumePendingPaymentsAsync();
    }

    public async Task<TicketingOutcome<ReservationResponse>> ReserveAsync(string idempotencyKey, ReservationRequest request)
    {
        var sessionKey = SessionKey(request.EventId!, request.Date);
        var sessionGate = GetSessionGate(sessionKey);
        await sessionGate.WaitAsync();
        try
        {
            await _databaseGate.WaitAsync();
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction(deferred: false);
                var requestHash = Hash($"{request.EventId}\n{FormatDate(request.Date)}\n{request.Quantity.ToString(CultureInfo.InvariantCulture)}");
                var cached = ReadReservationIdempotency(connection, transaction, idempotencyKey);
                if (cached is not null)
                {
                    transaction.Commit();
                    return cached.RequestHash == requestHash
                        ? ToReservationOutcome(cached.Response)
                        : FailedReservation("IDEMPOTENCY_KEY_REUSED", "Idempotency-Key was already used with a different reservation request.");
                }

                var date = FormatDate(request.Date);
                var capacity = ReadCapacity(connection, transaction, request.EventId!, date);
                if (capacity is null)
                {
                    var result = CommitReservationResult(connection, transaction, idempotencyKey, requestHash,
                        Error(404, "NOT_FOUND", "The event session does not exist."));
                    return ToReservationOutcome(result);
                }

                var state = LoadSessionState(connection, transaction, request.EventId!, date);
                ExpireDueReservations(connection, transaction, request.EventId!, date, state, DateTimeOffset.UtcNow);
                var taken = state.Values
                    .Where(reservation => reservation.Status is "reserved" or "confirmed")
                    .SelectMany(reservation => reservation.TicketNumbers)
                    .ToHashSet();
                var tickets = Enumerable.Range(1, capacity.Value).Where(number => !taken.Contains(number)).Take(request.Quantity).ToArray();
                if (tickets.Length != request.Quantity)
                {
                    var result = CommitReservationResult(connection, transaction, idempotencyKey, requestHash,
                        Error(409, "INSUFFICIENT_INVENTORY", "The event session does not have enough available tickets."));
                    return ToReservationOutcome(result);
                }

                var reservationId = Guid.NewGuid();
                var reservation = new ReservationResponse(
                    reservationId.ToString(), request.EventId!, request.Date, request.Quantity, tickets,
                    DateTimeOffset.UtcNow.AddSeconds(_options.ReservationTtlSeconds), "reserved");
                AppendEvent(connection, transaction, request.EventId!, date, "ReservationCreated", reservation);
                Execute(connection, transaction,
                    "INSERT INTO ReservationIndex (reservation_id, event_id, session_date) VALUES ($id, $event, $date);",
                    ("$id", reservationId.ToString()), ("$event", request.EventId), ("$date", date));
                var reservationResult = CommitReservationResult(connection, transaction, idempotencyKey, requestHash, new ApiResult(201, reservation));
                return ToReservationOutcome(reservationResult);
            }
            finally
            {
                _databaseGate.Release();
            }
        }
        finally
        {
            sessionGate.Release();
        }
    }

    public async Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId)
    {
        var location = await FindReservationLocationAsync(reservationId);
        if (location is null)
        {
            return TicketingOutcome<ReservationResponse>.Failed("NOT_FOUND", "The reservation does not exist.");
        }

        var gate = GetSessionGate(SessionKey(location.EventId, ParseDate(location.Date)));
        await gate.WaitAsync();
        try
        {
            await _databaseGate.WaitAsync();
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction(deferred: false);
                var state = LoadSessionState(connection, transaction, location.EventId, location.Date);
                ExpireDueReservations(connection, transaction, location.EventId, location.Date, state, DateTimeOffset.UtcNow);
                transaction.Commit();
                return state.TryGetValue(reservationId, out var reservation)
                    ? TicketingOutcome<ReservationResponse>.Success(reservation)
                    : TicketingOutcome<ReservationResponse>.Failed("NOT_FOUND", "The reservation does not exist.");
            }
            finally
            {
                _databaseGate.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date)
    {
        var gate = GetSessionGate(SessionKey(eventId, date));
        await gate.WaitAsync();
        try
        {
            await _databaseGate.WaitAsync();
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction(deferred: false);
                var formattedDate = FormatDate(date);
                var capacity = ReadCapacity(connection, transaction, eventId, formattedDate);
                if (capacity is null)
                {
                    transaction.Commit();
                    return TicketingOutcome<AvailabilityResponse>.Failed("NOT_FOUND", "The event session does not exist.");
                }

                var state = LoadSessionState(connection, transaction, eventId, formattedDate);
                ExpireDueReservations(connection, transaction, eventId, formattedDate, state, DateTimeOffset.UtcNow);
                var sold = state.Values.Where(reservation => reservation.Status == "confirmed").Sum(reservation => reservation.Quantity);
                var reserved = state.Values.Where(reservation => reservation.Status == "reserved").Sum(reservation => reservation.Quantity);
                transaction.Commit();
                return TicketingOutcome<AvailabilityResponse>.Success(
                    new AvailabilityResponse(eventId, date, capacity.Value, sold, reserved, capacity.Value - sold - reserved));
            }
            finally
            {
                _databaseGate.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TicketingOutcome<ReservationResponse>> PayAsync(
        Guid reservationId, string paymentRequestId, int latencyMs, bool simulateFailure)
    {
        var key = new PaymentKey(reservationId.ToString(), paymentRequestId);
        var requestHash = Hash($"{key.ReservationId}\n{paymentRequestId}\n{latencyMs.ToString(CultureInfo.InvariantCulture)}\n{(simulateFailure ? "true" : "false")}");
        var reservationLocation = await FindReservationLocationAsync(reservationId);
        PendingPayment? startProcessing = null;
        Task<ApiResult>? operation = null;
        ApiResult? immediate = null;

        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var existing = ReadPaymentRequest(connection, transaction, key);
            if (existing is not null)
            {
                if (existing.RequestHash != requestHash)
                {
                    immediate = Error(409, "IDEMPOTENCY_KEY_REUSED", "paymentRequestId was already used with different payment input.");
                }
                else if (existing.State == "completed")
                {
                    immediate = existing.Response!;
                }
                else
                {
                    operation = GetOrCreatePendingPayment(key, existing.LatencyMs, existing.SimulateFailure, out startProcessing);
                }
            }
            else if (reservationLocation is null)
            {
                immediate = Error(404, "NOT_FOUND", "The reservation does not exist.");
                InsertCompletedPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure, immediate);
            }
            else
            {
                var state = LoadSessionState(connection, transaction, reservationLocation.EventId, reservationLocation.Date);
                    ExpireDueReservations(connection, transaction, reservationLocation.EventId, reservationLocation.Date, state, DateTimeOffset.UtcNow);
                    if (!state.TryGetValue(reservationId, out var reservation))
                    {
                        immediate = Error(404, "NOT_FOUND", "The reservation does not exist.");
                    }
                    else if (reservation.Status == "expired")
                    {
                        immediate = Error(409, "RESERVATION_EXPIRED", "The reservation has expired and cannot be paid.");
                    }
                    else if (reservation.Status == "confirmed")
                    {
                        immediate = Error(409, "ALREADY_CONFIRMED", "The reservation has already been confirmed by another payment request.");
                    }

                        if (immediate is not null)
                        {
                            InsertCompletedPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure, immediate);
                        }
                        else
                        {
                            InsertPendingPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure);
                            operation = GetOrCreatePendingPayment(key, latencyMs, simulateFailure, out startProcessing);
                        }

                        transaction.Commit();
                    }

            if (reservationLocation is null || existing is not null)
            {
                transaction.Commit();
            }
        }
        finally
        {
            _databaseGate.Release();
        }

        if (startProcessing is not null)
        {
            _ = RunPaymentAsync(startProcessing);
        }

        if (immediate is not null)
        {
            return ToReservationOutcome(immediate);
        }

        var completed = await operation!;
        return ToReservationOutcome(completed);
    }

    public async Task<IReadOnlyList<OutboxMessage>> ReadPendingOutboxAsync(CancellationToken cancellationToken)
    {
        var messages = new List<OutboxMessage>();
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT message_id, event_id, session_date, revision, event_type, payload FROM OutboxMessages WHERE published_at IS NULL ORDER BY message_id LIMIT 100;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                messages.Add(new OutboxMessage(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetString(5)));
            }

            return messages;
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    public async Task MarkOutboxPublishedAsync(long messageId, CancellationToken cancellationToken)
    {
        await _databaseGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            Execute(connection, transaction,
                "UPDATE OutboxMessages SET published_at = $published WHERE message_id = $id AND published_at IS NULL;",
                ("$published", FormatTimestamp(DateTimeOffset.UtcNow)), ("$id", messageId));
            transaction.Commit();
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private async Task ResumePendingPaymentsAsync()
    {
        var payments = new List<PendingPayment>();
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT reservation_id, payment_request_id, latency_ms, simulate_failure FROM PaymentRequests WHERE state = 'processing';";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = new PaymentKey(reader.GetString(0), reader.GetString(1));
                var payment = GetOrCreatePendingPayment(key, reader.GetInt32(2), reader.GetInt32(3) != 0, out var start);
                if (start is not null)
                {
                    payments.Add(start);
                }
            }
        }
        finally
        {
            _databaseGate.Release();
        }

        foreach (var payment in payments)
        {
            _ = RunPaymentAsync(payment);
        }
    }

    private async Task RunPaymentAsync(PendingPayment payment)
    {
        try
        {
            if (payment.LatencyMs > 0)
            {
                await Task.Delay(payment.LatencyMs);
            }

            payment.Completion.TrySetResult(await CompletePaymentAsync(payment));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Payment processing failed for reservation {ReservationId} and request {PaymentRequestId}.",
                payment.Key.ReservationId, payment.Key.PaymentRequestId);
            payment.Completion.TrySetException(exception);
        }
        finally
        {
            await _databaseGate.WaitAsync();
            try
            {
                _pendingPayments.Remove(payment.Key);
            }
            finally
            {
                _databaseGate.Release();
            }
        }
    }

    private async Task<ApiResult> CompletePaymentAsync(PendingPayment payment)
    {
        var location = await FindReservationLocationAsync(Guid.Parse(payment.Key.ReservationId));
        if (location is null)
        {
            throw new InvalidOperationException("A persisted payment references a missing reservation.");
        }

        var gate = GetSessionGate(SessionKey(location.EventId, ParseDate(location.Date)));
        await gate.WaitAsync();
        try
        {
            await _databaseGate.WaitAsync();
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction(deferred: false);
                var stored = ReadPaymentRequest(connection, transaction, payment.Key)
                    ?? throw new InvalidOperationException("The pending payment request was not persisted.");
                if (stored.State == "completed")
                {
                    transaction.Commit();
                    return stored.Response!;
                }

                var state = LoadSessionState(connection, transaction, location.EventId, location.Date);
                ExpireDueReservations(connection, transaction, location.EventId, location.Date, state, DateTimeOffset.UtcNow);
                if (!state.TryGetValue(Guid.Parse(payment.Key.ReservationId), out var reservation))
                {
                    throw new InvalidOperationException("The payment reservation is missing from its event stream.");
                }

                ApiResult result;
                if (reservation.Status == "expired")
                {
                    result = Error(409, "RESERVATION_EXPIRED", "The reservation has expired and cannot be paid.");
                }
                else if (reservation.Status == "confirmed")
                {
                    result = Error(409, "ALREADY_CONFIRMED", "The reservation has already been confirmed by another payment request.");
                }
                else if (payment.SimulateFailure)
                {
                    AppendEvent(connection, transaction, location.EventId, location.Date, "PaymentFailed",
                        new PaymentFailedEvent(payment.Key.ReservationId, payment.Key.PaymentRequestId));
                    result = Error(402, "PAYMENT_FAILED", "The simulated payment was declined.");
                }
                else
                {
                    AppendEvent(connection, transaction, location.EventId, location.Date, "ReservationConfirmed",
                        new ReservationTransitionEvent(payment.Key.ReservationId, payment.Key.PaymentRequestId));
                    result = new ApiResult(200, reservation with { Status = "confirmed" });
                }

                Execute(connection, transaction,
                    "UPDATE PaymentRequests SET state = 'completed', response_status = $status, response_json = $body WHERE reservation_id = $reservation AND payment_request_id = $paymentId;",
                    ("$status", result.StatusCode), ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)),
                    ("$reservation", payment.Key.ReservationId), ("$paymentId", payment.Key.PaymentRequestId));
                transaction.Commit();
                return result;
            }
            finally
            {
                _databaseGate.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ReservationLocation?> FindReservationLocationAsync(Guid reservationId)
    {
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT event_id, session_date FROM ReservationIndex WHERE reservation_id = $id;";
            command.Parameters.AddWithValue("$id", reservationId.ToString());
            using var reader = command.ExecuteReader();
            return reader.Read() ? new ReservationLocation(reader.GetString(0), reader.GetString(1)) : null;
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private static Dictionary<Guid, ReservationResponse> LoadSessionState(
        SqliteConnection connection, SqliteTransaction transaction, string eventId, string date)
    {
        var reservations = new Dictionary<Guid, ReservationResponse>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT event_type, payload FROM DomainEvents WHERE event_id = $event AND session_date = $date ORDER BY revision;";
        command.Parameters.AddWithValue("$event", eventId);
        command.Parameters.AddWithValue("$date", date);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var eventType = reader.GetString(0);
            var payload = reader.GetString(1);
            if (eventType == "ReservationCreated")
            {
                var reservation = JsonSerializer.Deserialize<ReservationResponse>(payload, TicketingJson.Options)
                    ?? throw new InvalidDataException("A reservation event contained an empty payload.");
                reservations.Add(Guid.Parse(reservation.ReservationId), reservation);
            }
            else if (eventType is "ReservationConfirmed" or "ReservationExpired")
            {
                var transition = JsonSerializer.Deserialize<ReservationTransitionEvent>(payload, TicketingJson.Options)
                    ?? throw new InvalidDataException("A reservation transition event contained an empty payload.");
                var id = Guid.Parse(transition.ReservationId);
                if (!reservations.TryGetValue(id, out var reservation))
                {
                    throw new InvalidDataException($"Event stream transition references missing reservation '{id}'.");
                }

                reservations[id] = reservation with { Status = eventType == "ReservationConfirmed" ? "confirmed" : "expired" };
            }
        }

        return reservations;
    }

    private void ExpireDueReservations(
        SqliteConnection connection, SqliteTransaction transaction, string eventId, string date,
        Dictionary<Guid, ReservationResponse> state, DateTimeOffset now)
    {
        foreach (var reservation in state.Values.Where(item => item.Status == "reserved" && item.ExpiresAt <= now).ToArray())
        {
            AppendEvent(connection, transaction, eventId, date, "ReservationExpired",
                new ReservationTransitionEvent(reservation.ReservationId, null));
            state[Guid.Parse(reservation.ReservationId)] = reservation with { Status = "expired" };
        }
    }

    private static void AppendEvent(
        SqliteConnection connection, SqliteTransaction transaction,
        string eventId, string date, string eventType, object payload)
    {
        Execute(connection, transaction,
            "UPDATE EventStreams SET revision = revision + 1 WHERE event_id = $event AND session_date = $date;",
            ("$event", eventId), ("$date", date));
        var revision = Convert.ToInt64(Scalar(connection, transaction,
            "SELECT revision FROM EventStreams WHERE event_id = $event AND session_date = $date;",
            ("$event", eventId), ("$date", date)), CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(payload, TicketingJson.Options);
        var occurredAt = FormatTimestamp(DateTimeOffset.UtcNow);
        Execute(connection, transaction,
            "INSERT INTO DomainEvents (event_id, session_date, revision, event_type, payload, occurred_at) VALUES ($event, $date, $revision, $type, $payload, $occurred);",
            ("$event", eventId), ("$date", date), ("$revision", revision), ("$type", eventType), ("$payload", json), ("$occurred", occurredAt));
        Execute(connection, transaction,
            "INSERT INTO OutboxMessages (event_id, session_date, revision, event_type, payload, occurred_at) VALUES ($event, $date, $revision, $type, $payload, $occurred);",
            ("$event", eventId), ("$date", date), ("$revision", revision), ("$type", eventType), ("$payload", json), ("$occurred", occurredAt));
    }

    private static int? ReadCapacity(SqliteConnection connection, SqliteTransaction transaction, string eventId, string date)
    {
        var value = Scalar(connection, transaction,
            "SELECT capacity FROM EventStreams WHERE event_id = $event AND session_date = $date;",
            ("$event", eventId), ("$date", date));
        return value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static CachedResult? ReadReservationIdempotency(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = CreateCommand(connection, transaction,
            "SELECT request_hash, response_status, response_json FROM ReservationIdempotency WHERE idempotency_key = $key;",
            ("$key", key));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new CachedResult(reader.GetString(0), ReadResult(reader.GetInt32(1), reader.GetString(2))) : null;
    }

    private static StoredPayment? ReadPaymentRequest(SqliteConnection connection, SqliteTransaction transaction, PaymentKey key)
    {
        using var command = CreateCommand(connection, transaction,
            "SELECT request_hash, state, response_status, response_json, latency_ms, simulate_failure FROM PaymentRequests WHERE reservation_id = $reservation AND payment_request_id = $payment;",
            ("$reservation", key.ReservationId), ("$payment", key.PaymentRequestId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new StoredPayment(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : ReadResult(reader.GetInt32(2), reader.GetString(3)), reader.GetInt32(4), reader.GetInt32(5) != 0)
            : null;
    }

    private static ApiResult CommitReservationResult(
        SqliteConnection connection, SqliteTransaction transaction, string key, string requestHash, ApiResult result)
    {
        Execute(connection, transaction,
            "INSERT INTO ReservationIdempotency (idempotency_key, request_hash, response_status, response_json) VALUES ($key, $hash, $status, $body);",
            ("$key", key), ("$hash", requestHash), ("$status", result.StatusCode),
            ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)));
        transaction.Commit();
        return result;
    }

    private static void InsertPendingPayment(
        SqliteConnection connection, SqliteTransaction transaction, PaymentKey key, string hash, int latency, bool failure) =>
        Execute(connection, transaction,
            "INSERT INTO PaymentRequests (reservation_id, payment_request_id, request_hash, state, response_status, response_json, latency_ms, simulate_failure) VALUES ($reservation, $payment, $hash, 'processing', NULL, NULL, $latency, $failure);",
            ("$reservation", key.ReservationId), ("$payment", key.PaymentRequestId), ("$hash", hash),
            ("$latency", latency), ("$failure", failure ? 1 : 0));

    private static void InsertCompletedPayment(
        SqliteConnection connection, SqliteTransaction transaction, PaymentKey key, string hash,
        int latency, bool failure, ApiResult result) =>
        Execute(connection, transaction,
            "INSERT INTO PaymentRequests (reservation_id, payment_request_id, request_hash, state, response_status, response_json, latency_ms, simulate_failure) VALUES ($reservation, $payment, $hash, 'completed', $status, $body, $latency, $failure);",
            ("$reservation", key.ReservationId), ("$payment", key.PaymentRequestId), ("$hash", hash),
            ("$status", result.StatusCode), ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)),
            ("$latency", latency), ("$failure", failure ? 1 : 0));

    private Task<ApiResult> GetOrCreatePendingPayment(PaymentKey key, int latency, bool failure, out PendingPayment? start)
    {
        if (_pendingPayments.TryGetValue(key, out var pending))
        {
            start = null;
            return pending.Completion.Task;
        }

        var completion = new TaskCompletionSource<ApiResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = completion.Task.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        start = new PendingPayment(key, latency, failure, completion);
        _pendingPayments.Add(key, start);
        return completion.Task;
    }

    private static ApiResult ReadResult(int status, string json) => new(status,
        status is 200 or 201
            ? JsonSerializer.Deserialize<ReservationResponse>(json, TicketingJson.Options)
                ?? throw new InvalidDataException("A stored reservation response was empty.")
            : JsonSerializer.Deserialize<ApiError>(json, TicketingJson.Options)
                ?? throw new InvalidDataException("A stored error response was empty."));

    private static TicketingOutcome<ReservationResponse> ToReservationOutcome(ApiResult result) =>
        result.Body is ReservationResponse reservation
            ? TicketingOutcome<ReservationResponse>.Success(reservation)
            : result.Body is ApiError error
                ? TicketingOutcome<ReservationResponse>.Failed(error.Reason, error.Message)
                : throw new InvalidDataException("A stored command response had an unsupported body.");

    private static TicketingOutcome<ReservationResponse> FailedReservation(string reason, string message) =>
        TicketingOutcome<ReservationResponse>.Failed(reason, message);

    private static ApiResult Error(int status, string reason, string message) => new(status, new ApiError(reason, message));

    private SemaphoreSlim GetSessionGate(string sessionKey)
    {
        lock (_sessionGates)
        {
            if (!_sessionGates.TryGetValue(sessionKey, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _sessionGates.Add(sessionKey, gate);
            }

            return gate;
        }
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    private static string SessionKey(string eventId, DateOnly date) => $"{eventId}\n{FormatDate(date)}";
    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly ParseDate(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string FormatTimestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record CachedResult(string RequestHash, ApiResult Response);
    private sealed record StoredPayment(string RequestHash, string State, ApiResult? Response, int LatencyMs, bool SimulateFailure);
    private sealed record ReservationLocation(string EventId, string Date);
    private sealed record ReservationTransitionEvent(string ReservationId, string? PaymentRequestId);
    private sealed record PaymentFailedEvent(string ReservationId, string PaymentRequestId);
    private sealed record PendingPayment(PaymentKey Key, int LatencyMs, bool SimulateFailure, TaskCompletionSource<ApiResult> Completion);
    private sealed record PaymentKey(string ReservationId, string PaymentRequestId);
}
