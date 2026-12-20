using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Monolith;
using Monolith.Application;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Monolith.Infrastructure;

public sealed class SqliteTicketingStorage : ITicketingStorage
{
    private readonly TicketingOptions _options;
    private readonly ILogger<SqliteTicketingStorage> _logger;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _databaseGate = new(1, 1);
    private readonly Dictionary<PaymentKey, PendingPayment> _pendingPayments = [];

    public SqliteTicketingStorage(TicketingOptions options, ILogger<SqliteTicketingStorage> logger)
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
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build();
            fixtures = deserializer.Deserialize<FixtureManifest>(fixtureText)
                ?? throw new InvalidDataException("The test fixture manifest is empty.");
        }
        catch (YamlDotNet.Core.YamlException exception)
        {
            throw new InvalidDataException("The test fixture manifest is not valid YAML.", exception);
        }

        if (!DateOnly.TryParseExact(fixtures.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fixtureDate)
            || fixtures.Sessions is null
            || fixtures.Sessions.Count == 0
            || fixtures.Sessions.Any(session =>
                string.IsNullOrWhiteSpace(session.EventId) || session.Capacity < 1)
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
                    CREATE TABLE IF NOT EXISTS EventSessions (
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        capacity INTEGER NOT NULL CHECK (capacity > 0),
                        PRIMARY KEY (event_id, session_date)
                    );
                    CREATE TABLE IF NOT EXISTS Reservations (
                        reservation_id TEXT PRIMARY KEY,
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        quantity INTEGER NOT NULL CHECK (quantity > 0),
                        ticket_numbers_json TEXT NOT NULL,
                        expires_at TEXT NOT NULL,
                        status TEXT NOT NULL CHECK (status IN ('reserved', 'confirmed', 'expired')),
                        FOREIGN KEY (event_id, session_date) REFERENCES EventSessions(event_id, session_date)
                    );
                    CREATE TABLE IF NOT EXISTS Tickets (
                        event_id TEXT NOT NULL,
                        session_date TEXT NOT NULL,
                        ticket_number INTEGER NOT NULL,
                        status TEXT NOT NULL CHECK (status IN ('available', 'reserved', 'sold')),
                        reservation_id TEXT NULL,
                        PRIMARY KEY (event_id, session_date, ticket_number),
                        FOREIGN KEY (event_id, session_date) REFERENCES EventSessions(event_id, session_date),
                        FOREIGN KEY (reservation_id) REFERENCES Reservations(reservation_id)
                    );
                    CREATE INDEX IF NOT EXISTS IX_Reservations_SessionStatus
                        ON Reservations(event_id, session_date, status);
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
                    """;
                schema.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var fixture in fixtures.Sessions)
            {
                SeedSession(connection, transaction, fixture.EventId, fixtureDate, fixture.Capacity);
            }

            transaction.Commit();
        }
        finally
        {
            _databaseGate.Release();
        }

        await ResumePendingPaymentsAsync();
    }

    public Task<TicketingOutcome<ReservationResponse>> ReserveAsync(
        string idempotencyKey,
        ReservationRequest request) =>
        ConvertOutcome<ReservationResponse>(ReserveCoreAsync(idempotencyKey, request));

    public Task<TicketingOutcome<ReservationResponse>> GetReservationAsync(Guid reservationId) =>
        ConvertOutcome<ReservationResponse>(GetReservationCoreAsync(reservationId));

    public Task<TicketingOutcome<AvailabilityResponse>> GetAvailabilityAsync(string eventId, DateOnly date) =>
        ConvertOutcome<AvailabilityResponse>(GetAvailabilityCoreAsync(eventId, date));

    public Task<TicketingOutcome<ReservationResponse>> PayAsync(
        Guid reservationId,
        string paymentRequestId,
        int latencyMs,
        bool simulateFailure) =>
        ConvertOutcome<ReservationResponse>(
            PayCoreAsync(reservationId, paymentRequestId, latencyMs, simulateFailure));

    private async Task<ApiResult> ReserveCoreAsync(string idempotencyKey, ReservationRequest request)
    {
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var requestHash = Hash($"{request.EventId}\n{FormatDate(request.Date)}\n{request.Quantity}");

            var cached = ReadReservationIdempotency(connection, transaction, idempotencyKey);
            if (cached is not null)
            {
                transaction.Commit();
                return cached.RequestHash == requestHash
                    ? cached.Response
                    : ApiResult.Error(409, "IDEMPOTENCY_KEY_REUSED", "Idempotency-Key was already used with a different reservation request.");
            }

            var date = FormatDate(request.Date);
            var eventExists = ScalarInt(
                connection,
                transaction,
                "SELECT COUNT(*) FROM EventSessions WHERE event_id = $event AND session_date = $date;",
                ("$event", request.EventId),
                ("$date", date)) == 1;
            if (!eventExists)
            {
                return CommitReservationResult(
                    connection,
                    transaction,
                    idempotencyKey,
                    requestHash,
                    ApiResult.Error(404, "NOT_FOUND", "The event session does not exist."));
            }

            ExpireDueReservations(connection, transaction, request.EventId!, date, DateTimeOffset.UtcNow);

            var tickets = new List<int>();
            using (var command = CreateCommand(
                connection,
                transaction,
                """
                SELECT ticket_number FROM Tickets
                WHERE event_id = $event AND session_date = $date AND status = 'available'
                ORDER BY ticket_number LIMIT $quantity;
                """,
                ("$event", request.EventId),
                ("$date", date),
                ("$quantity", request.Quantity)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    tickets.Add(reader.GetInt32(0));
                }
            }

            if (tickets.Count != request.Quantity)
            {
                return CommitReservationResult(
                    connection,
                    transaction,
                    idempotencyKey,
                    requestHash,
                    ApiResult.Error(409, "INSUFFICIENT_INVENTORY", "The event session does not have enough available tickets."));
            }

            var reservationId = Guid.NewGuid();
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(_options.ReservationTtlSeconds);
            var reservation = new ReservationResponse(
                reservationId.ToString(),
                request.EventId!,
                request.Date,
                request.Quantity,
                tickets,
                expiresAt,
                "reserved");

            Execute(
                connection,
                transaction,
                """
                INSERT INTO Reservations (
                    reservation_id, event_id, session_date, quantity, ticket_numbers_json, expires_at, status
                ) VALUES ($id, $event, $date, $quantity, $tickets, $expires, 'reserved');
                """,
                ("$id", reservationId.ToString()),
                ("$event", request.EventId),
                ("$date", date),
                ("$quantity", request.Quantity),
                ("$tickets", JsonSerializer.Serialize(tickets, TicketingJson.Options)),
                ("$expires", FormatTimestamp(expiresAt)));

            foreach (var ticketNumber in tickets)
            {
                var updated = Execute(
                    connection,
                    transaction,
                    """
                    UPDATE Tickets
                    SET status = 'reserved', reservation_id = $reservation
                    WHERE event_id = $event AND session_date = $date
                      AND ticket_number = $ticket AND status = 'available';
                    """,
                    ("$reservation", reservationId.ToString()),
                    ("$event", request.EventId),
                    ("$date", date),
                    ("$ticket", ticketNumber));
                if (updated != 1)
                {
                    throw new InvalidOperationException("Ticket inventory changed during an atomic reservation.");
                }
            }

            return CommitReservationResult(
                connection,
                transaction,
                idempotencyKey,
                requestHash,
                new ApiResult(201, reservation));
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private async Task<ApiResult> GetReservationCoreAsync(Guid reservationId)
    {
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var reservation = ReadReservation(connection, transaction, reservationId.ToString());
            if (reservation is null)
            {
                transaction.Commit();
                return ApiResult.Error(404, "NOT_FOUND", "The reservation does not exist.");
            }

            ExpireIfDue(connection, transaction, reservation, DateTimeOffset.UtcNow);
            reservation = ReadReservation(connection, transaction, reservationId.ToString())!;
            transaction.Commit();
            return new ApiResult(200, reservation);
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private async Task<ApiResult> GetAvailabilityCoreAsync(string eventId, DateOnly date)
    {
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var formattedDate = FormatDate(date);
            var capacityValue = Scalar(
                connection,
                transaction,
                "SELECT capacity FROM EventSessions WHERE event_id = $event AND session_date = $date;",
                ("$event", eventId),
                ("$date", formattedDate));

            if (capacityValue is null || capacityValue is DBNull)
            {
                transaction.Commit();
                return ApiResult.Error(404, "NOT_FOUND", "The event session does not exist.");
            }

            ExpireDueReservations(connection, transaction, eventId, formattedDate, DateTimeOffset.UtcNow);
            var capacity = Convert.ToInt32(capacityValue, CultureInfo.InvariantCulture);
            var sold = CountTickets(connection, transaction, eventId, formattedDate, "sold");
            var reserved = CountTickets(connection, transaction, eventId, formattedDate, "reserved");
            var available = CountTickets(connection, transaction, eventId, formattedDate, "available");
            transaction.Commit();

            return new ApiResult(200, new AvailabilityResponse(eventId, date, capacity, sold, reserved, available));
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private async Task<ApiResult> PayCoreAsync(
        Guid reservationId,
        string paymentRequestId,
        int latencyMs,
        bool simulateFailure)
    {
        var key = new PaymentKey(reservationId.ToString(), paymentRequestId);
        var requestHash = Hash(
            $"{key.ReservationId}\n{paymentRequestId}\n{latencyMs.ToString(CultureInfo.InvariantCulture)}\n{(simulateFailure ? "true" : "false")}");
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
                    immediate = ApiResult.Error(409, "IDEMPOTENCY_KEY_REUSED", "paymentRequestId was already used with different payment input.");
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
            else
            {
                var reservation = ReadReservation(connection, transaction, key.ReservationId);
                if (reservation is null)
                {
                    immediate = ApiResult.Error(404, "NOT_FOUND", "The reservation does not exist.");
                    InsertCompletedPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure, immediate);
                }
                else
                {
                    ExpireIfDue(connection, transaction, reservation, DateTimeOffset.UtcNow);
                    reservation = ReadReservation(connection, transaction, key.ReservationId)!;

                    if (reservation.Status == "expired")
                    {
                        immediate = ApiResult.Error(409, "RESERVATION_EXPIRED", "The reservation has expired and cannot be paid.");
                        InsertCompletedPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure, immediate);
                    }
                    else if (reservation.Status == "confirmed")
                    {
                        immediate = ApiResult.Error(409, "ALREADY_CONFIRMED", "The reservation has already been confirmed by another payment request.");
                        InsertCompletedPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure, immediate);
                    }
                    else
                    {
                        InsertPendingPayment(connection, transaction, key, requestHash, latencyMs, simulateFailure);
                        operation = GetOrCreatePendingPayment(key, latencyMs, simulateFailure, out startProcessing);
                    }
                }
            }

            transaction.Commit();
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
            return immediate;
        }

        return await operation!;
    }

    private async Task ResumePendingPaymentsAsync()
    {
        var pending = new List<PendingPayment>();
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT reservation_id, payment_request_id, latency_ms, simulate_failure
                FROM PaymentRequests WHERE state = 'processing';
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = new PaymentKey(reader.GetString(0), reader.GetString(1));
                var operation = GetOrCreatePendingPayment(
                    key,
                    reader.GetInt32(2),
                    reader.GetInt32(3) != 0,
                    out var start);
                if (start is not null)
                {
                    pending.Add(start);
                }
            }
        }
        finally
        {
            _databaseGate.Release();
        }

        foreach (var payment in pending)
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

            var result = await CompletePaymentAsync(payment);
            payment.Completion.TrySetResult(result);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Payment processing failed for reservation {ReservationId} and request {PaymentRequestId}.",
                payment.Key.ReservationId,
                payment.Key.PaymentRequestId);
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
        await _databaseGate.WaitAsync();
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            var stored = ReadPaymentRequest(connection, transaction, payment.Key);
            if (stored is null)
            {
                throw new InvalidOperationException("The pending payment request was not persisted.");
            }

            if (stored.State == "completed")
            {
                transaction.Commit();
                return stored.Response!;
            }

            var reservation = ReadReservation(connection, transaction, payment.Key.ReservationId);
            ApiResult result;
            if (reservation is null)
            {
                result = ApiResult.Error(404, "NOT_FOUND", "The reservation does not exist.");
            }
            else
            {
                ExpireIfDue(connection, transaction, reservation, DateTimeOffset.UtcNow);
                reservation = ReadReservation(connection, transaction, payment.Key.ReservationId)!;

                if (reservation.Status == "expired")
                {
                    result = ApiResult.Error(409, "RESERVATION_EXPIRED", "The reservation has expired and cannot be paid.");
                }
                else if (reservation.Status == "confirmed")
                {
                    result = ApiResult.Error(409, "ALREADY_CONFIRMED", "The reservation has already been confirmed by another payment request.");
                }
                else if (payment.SimulateFailure)
                {
                    result = ApiResult.Error(402, "PAYMENT_FAILED", "The simulated payment was declined.");
                }
                else
                {
                    Execute(
                        connection,
                        transaction,
                        "UPDATE Tickets SET status = 'sold' WHERE reservation_id = $reservation AND status = 'reserved';",
                        ("$reservation", payment.Key.ReservationId));
                    Execute(
                        connection,
                        transaction,
                        "UPDATE Reservations SET status = 'confirmed' WHERE reservation_id = $reservation AND status = 'reserved';",
                        ("$reservation", payment.Key.ReservationId));
                    result = new ApiResult(200, ReadReservation(connection, transaction, payment.Key.ReservationId)!);
                }
            }

            Execute(
                connection,
                transaction,
                """
                UPDATE PaymentRequests
                SET state = 'completed', response_status = $status, response_json = $body
                WHERE reservation_id = $reservation AND payment_request_id = $paymentId;
                """,
                ("$status", result.StatusCode),
                ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)),
                ("$reservation", payment.Key.ReservationId),
                ("$paymentId", payment.Key.PaymentRequestId));
            transaction.Commit();
            return result;
        }
        finally
        {
            _databaseGate.Release();
        }
    }

    private Task<ApiResult> GetOrCreatePendingPayment(
        PaymentKey key,
        int latencyMs,
        bool simulateFailure,
        out PendingPayment? startProcessing)
    {
        if (_pendingPayments.TryGetValue(key, out var existing))
        {
            startProcessing = null;
            return existing.Completion.Task;
        }

        var completion = new TaskCompletionSource<ApiResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = completion.Task.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        startProcessing = new PendingPayment(key, latencyMs, simulateFailure, completion);
        _pendingPayments.Add(key, startProcessing);
        return completion.Task;
    }

    private static ApiResult CommitReservationResult(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string idempotencyKey,
        string requestHash,
        ApiResult result)
    {
        Execute(
            connection,
            transaction,
            """
            INSERT INTO ReservationIdempotency (idempotency_key, request_hash, response_status, response_json)
            VALUES ($key, $hash, $status, $body);
            """,
            ("$key", idempotencyKey),
            ("$hash", requestHash),
            ("$status", result.StatusCode),
            ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)));
        transaction.Commit();
        return result;
    }

    private static void InsertPendingPayment(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PaymentKey key,
        string requestHash,
        int latencyMs,
        bool simulateFailure)
    {
        Execute(
            connection,
            transaction,
            """
            INSERT INTO PaymentRequests (
                reservation_id, payment_request_id, request_hash, state,
                response_status, response_json, latency_ms, simulate_failure
            ) VALUES ($reservation, $paymentId, $hash, 'processing', NULL, NULL, $latency, $failure);
            """,
            ("$reservation", key.ReservationId),
            ("$paymentId", key.PaymentRequestId),
            ("$hash", requestHash),
            ("$latency", latencyMs),
            ("$failure", simulateFailure ? 1 : 0));
    }

    private static void InsertCompletedPayment(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PaymentKey key,
        string requestHash,
        int latencyMs,
        bool simulateFailure,
        ApiResult result)
    {
        Execute(
            connection,
            transaction,
            """
            INSERT INTO PaymentRequests (
                reservation_id, payment_request_id, request_hash, state,
                response_status, response_json, latency_ms, simulate_failure
            ) VALUES ($reservation, $paymentId, $hash, 'completed', $status, $body, $latency, $failure);
            """,
            ("$reservation", key.ReservationId),
            ("$paymentId", key.PaymentRequestId),
            ("$hash", requestHash),
            ("$status", result.StatusCode),
            ("$body", JsonSerializer.Serialize(result.Body, TicketingJson.Options)),
            ("$latency", latencyMs),
            ("$failure", simulateFailure ? 1 : 0));
    }

    private static ReservationIdempotency? ReadReservationIdempotency(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key)
    {
        using var command = CreateCommand(
            connection,
            transaction,
            "SELECT request_hash, response_status, response_json FROM ReservationIdempotency WHERE idempotency_key = $key;",
            ("$key", key));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ReservationIdempotency(
                reader.GetString(0),
                ReadApiResult(reader.GetInt32(1), reader.GetString(2)))
            : null;
    }

    private static StoredPayment? ReadPaymentRequest(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PaymentKey key)
    {
        using var command = CreateCommand(
            connection,
            transaction,
            """
            SELECT request_hash, state, response_status, response_json, latency_ms, simulate_failure
            FROM PaymentRequests WHERE reservation_id = $reservation AND payment_request_id = $paymentId;
            """,
            ("$reservation", key.ReservationId),
            ("$paymentId", key.PaymentRequestId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var response = reader.IsDBNull(2)
            ? null
            : ReadApiResult(reader.GetInt32(2), reader.GetString(3));
        return new StoredPayment(
            reader.GetString(0),
            reader.GetString(1),
            response,
            reader.GetInt32(4),
            reader.GetInt32(5) != 0);
    }

    private static ReservationResponse? ReadReservation(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string reservationId)
    {
        using var command = CreateCommand(
            connection,
            transaction,
            """
            SELECT reservation_id, event_id, session_date, quantity, ticket_numbers_json, expires_at, status
            FROM Reservations WHERE reservation_id = $id;
            """,
            ("$id", reservationId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var ticketNumbers = JsonSerializer.Deserialize<int[]>(reader.GetString(4), TicketingJson.Options)
            ?? throw new InvalidDataException($"Reservation {reservationId} has invalid ticket data.");
        return new ReservationResponse(
            reader.GetString(0),
            reader.GetString(1),
            DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(3),
            ticketNumbers,
            DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetString(6));
    }

    private static void ExpireDueReservations(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventId,
        string date,
        DateTimeOffset now)
    {
        var expiredIds = new List<string>();
        using (var command = CreateCommand(
            connection,
            transaction,
            """
            SELECT reservation_id, expires_at FROM Reservations
            WHERE event_id = $event AND session_date = $date AND status = 'reserved';
            """,
            ("$event", eventId),
            ("$date", date)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var expiresAt = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                if (expiresAt <= now)
                {
                    expiredIds.Add(reader.GetString(0));
                }
            }
        }

        foreach (var reservationId in expiredIds)
        {
            ExpireReservation(connection, transaction, reservationId);
        }
    }

    private static void ExpireIfDue(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReservationResponse reservation,
        DateTimeOffset now)
    {
        if (reservation.Status == "reserved" && reservation.ExpiresAt <= now)
        {
            ExpireReservation(connection, transaction, reservation.ReservationId);
        }
    }

    private static void ExpireReservation(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string reservationId)
    {
        Execute(
            connection,
            transaction,
            "UPDATE Tickets SET status = 'available', reservation_id = NULL WHERE reservation_id = $id AND status = 'reserved';",
            ("$id", reservationId));
        Execute(
            connection,
            transaction,
            "UPDATE Reservations SET status = 'expired' WHERE reservation_id = $id AND status = 'reserved';",
            ("$id", reservationId));
    }

    private static void SeedSession(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventId,
        DateOnly date,
        int capacity)
    {
        var formattedDate = FormatDate(date);
        var existingCapacity = Scalar(
            connection,
            transaction,
            "SELECT capacity FROM EventSessions WHERE event_id = $event AND session_date = $date;",
            ("$event", eventId),
            ("$date", formattedDate));

        if (existingCapacity is null || existingCapacity is DBNull)
        {
            Execute(
                connection,
                transaction,
                "INSERT INTO EventSessions (event_id, session_date, capacity) VALUES ($event, $date, $capacity);",
                ("$event", eventId),
                ("$date", formattedDate),
                ("$capacity", capacity));
            for (var number = 1; number <= capacity; number++)
            {
                Execute(
                    connection,
                    transaction,
                    """
                    INSERT INTO Tickets (event_id, session_date, ticket_number, status, reservation_id)
                    VALUES ($event, $date, $number, 'available', NULL);
                    """,
                    ("$event", eventId),
                    ("$date", formattedDate),
                    ("$number", number));
            }
        }
        else
        {
            var storedCapacity = Convert.ToInt32(existingCapacity, CultureInfo.InvariantCulture);
            if (storedCapacity != capacity)
            {
                throw new InvalidDataException($"Fixture capacity for session '{eventId}' differs from the persisted database.");
            }

            var ticketCount = ScalarInt(
                connection,
                transaction,
                "SELECT COUNT(*) FROM Tickets WHERE event_id = $event AND session_date = $date;",
                ("$event", eventId),
                ("$date", formattedDate));
            if (ticketCount != capacity)
            {
                throw new InvalidDataException($"Ticket inventory for session '{eventId}' does not match its fixture capacity.");
            }
        }
    }

    private static int CountTickets(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventId,
        string date,
        string status) =>
        ScalarInt(
            connection,
            transaction,
            "SELECT COUNT(*) FROM Tickets WHERE event_id = $event AND session_date = $date AND status = $status;",
            ("$event", eventId),
            ("$date", date),
            ("$status", status));

    private static int Execute(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    private static int ScalarInt(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters) =>
        Convert.ToInt32(Scalar(connection, transaction, sql, parameters), CultureInfo.InvariantCulture);

    private static SqliteCommand CreateCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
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

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private static ApiResult ReadApiResult(int status, string body)
    {
        using var document = JsonDocument.Parse(body);
        return new ApiResult(status, document.RootElement.Clone());
    }

    private static async Task<TicketingOutcome<T>> ConvertOutcome<T>(Task<ApiResult> operation)
        where T : class
    {
        var result = await operation;
        var body = JsonSerializer.SerializeToElement(result.Body, TicketingJson.Options);
        if (result.StatusCode is StatusCodes.Status200OK or StatusCodes.Status201Created)
        {
            var value = body.Deserialize<T>(TicketingJson.Options)
                ?? throw new InvalidDataException("A successful SQLite operation returned an invalid response body.");
            return TicketingOutcome<T>.Success(value);
        }

        var error = body.Deserialize<ApiError>(TicketingJson.Options)
            ?? throw new InvalidDataException("A failed SQLite operation returned an invalid error body.");
        return TicketingOutcome<T>.Failed(error.Reason, error.Message);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private sealed record ReservationIdempotency(string RequestHash, ApiResult Response);

    private sealed record StoredPayment(
        string RequestHash,
        string State,
        ApiResult? Response,
        int LatencyMs,
        bool SimulateFailure);

    private readonly record struct PaymentKey(string ReservationId, string PaymentRequestId);

    private sealed record PendingPayment(
        PaymentKey Key,
        int LatencyMs,
        bool SimulateFailure,
        TaskCompletionSource<ApiResult> Completion);
}
