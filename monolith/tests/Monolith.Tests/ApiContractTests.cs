using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using Monolith;
using Xunit;

namespace Monolith.Tests;

public sealed class ApiContractTests
{
    private const string FixtureDate = "2099-12-31";

    [Fact]
    public async Task GeneratedOpenApiDocumentDescribesRoutesAndYamlIsNotServed()
    {
        await using var api = await MonolithApi.StartAsync();

        using var openApiResponse = await api.Client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResponse.StatusCode);
        using var document = JsonDocument.Parse(await openApiResponse.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/reservations", out _));
        Assert.True(paths.TryGetProperty("/reservations/{reservationId}/payments", out _));
        Assert.True(paths.TryGetProperty("/events/{eventId}/sessions/{date}/availability", out _));

        using var yamlResponse = await api.Client.GetAsync("/openapi.yaml");
        Assert.Equal(HttpStatusCode.NotFound, yamlResponse.StatusCode);
    }

    [Fact]
    public async Task SharedFixturesAreLoadedWithCanonicalCapacities()
    {
        await using var api = await MonolithApi.StartAsync();

        var expected = new Dictionary<string, int>
        {
            ["reservation-success"] = 5,
            ["insufficient-inventory"] = 2,
            ["atomicity"] = 2,
            ["reservation-idempotency"] = 2,
            ["payment-failure"] = 1,
            ["payment-retry"] = 1,
            ["payment-expired"] = 1,
            ["last-ticket"] = 1,
            ["concurrency-1000-for-10"] = 10,
            ["expiration"] = 1,
            ["payment-timeout"] = 1
        };

        foreach (var (eventId, capacity) in expected)
        {
            using var response = await api.Client.GetAsync(AvailabilityPath(eventId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var availability = await ReadBody<AvailabilityResponse>(response);
            Assert.Equal(FixtureDate, availability.Date.ToString("yyyy-MM-dd"));
            Assert.Equal(capacity, availability.Capacity);
            Assert.Equal(capacity, availability.Available);
            Assert.Equal(0, availability.Reserved);
            Assert.Equal(0, availability.Sold);
        }
    }

    [Fact]
    public async Task ReservationAndPaymentReturnSynchronousBodiesAndConsistentAvailability()
    {
        await using var api = await MonolithApi.StartAsync();

        using var created = await api.ReserveAsync("success", "reservation-success", 2);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var reservation = await ReadBody<ReservationResponse>(created);
        Assert.Equal("reserved", reservation.Status);
        Assert.Equal(2, reservation.Quantity);
        Assert.Equal(2, reservation.TicketNumbers.Distinct().Count());
        Assert.Equal(TimeSpan.Zero, reservation.ExpiresAt.Offset);
        Assert.InRange(reservation.ExpiresAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(6));

        using var payment = await api.PayAsync(reservation.ReservationId, "payment-success");
        Assert.Equal(HttpStatusCode.OK, payment.StatusCode);
        var confirmed = await ReadBody<ReservationResponse>(payment);
        Assert.Equal(reservation.ReservationId, confirmed.ReservationId);
        Assert.Equal("confirmed", confirmed.Status);

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("reservation-success"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(2, availability.Sold);
        Assert.Equal(0, availability.Reserved);
        Assert.Equal(3, availability.Available);

        using var getResponse = await api.Client.GetAsync($"/reservations/{reservation.ReservationId}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("confirmed", (await ReadBody<ReservationResponse>(getResponse)).Status);
    }

    [Fact]
    public async Task InvalidInputUnknownResourcesAndInsufficientInventoryUseContractErrors()
    {
        await using var api = await MonolithApi.StartAsync();

        using var missingKey = await api.Client.PostAsJsonAsync(
            "/reservations",
            new ReservationRequest("atomicity", DateOnly.Parse(FixtureDate), 1));
        AssertError(missingKey, HttpStatusCode.BadRequest, "INVALID_REQUEST");

        using var invalidQuantity = await api.ReserveAsync("invalid-quantity", "atomicity", 0);
        AssertError(invalidQuantity, HttpStatusCode.BadRequest, "INVALID_REQUEST");

        using var unknownEvent = await api.ReserveAsync("unknown-event", "not-a-fixture", 1);
        AssertError(unknownEvent, HttpStatusCode.NotFound, "NOT_FOUND");

        using var malformedReservationId = await api.Client.GetAsync("/reservations/not-a-uuid");
        AssertError(malformedReservationId, HttpStatusCode.BadRequest, "INVALID_REQUEST");

        using var unknownReservation = await api.Client.GetAsync($"/reservations/{Guid.NewGuid():D}");
        AssertError(unknownReservation, HttpStatusCode.NotFound, "NOT_FOUND");

        using var unknownAvailability = await api.Client.GetAsync(AvailabilityPath("not-a-fixture"));
        AssertError(unknownAvailability, HttpStatusCode.NotFound, "NOT_FOUND");

        using var allOrNothing = await api.ReserveAsync("atomic-too-many", "atomicity", 3);
        AssertError(allOrNothing, HttpStatusCode.Conflict, "INSUFFICIENT_INVENTORY");

        using var unchangedInventoryResponse = await api.Client.GetAsync(AvailabilityPath("atomicity"));
        var unchangedInventory = await ReadBody<AvailabilityResponse>(unchangedInventoryResponse);
        Assert.Equal(2, unchangedInventory.Available);
        Assert.Equal(0, unchangedInventory.Reserved);
        Assert.Equal(0, unchangedInventory.Sold);

        using var first = await api.ReserveAsync("insufficient-first", "insufficient-inventory", 1);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var insufficient = await api.ReserveAsync("insufficient-second", "insufficient-inventory", 2);
        AssertError(insufficient, HttpStatusCode.Conflict, "INSUFFICIENT_INVENTORY");

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("insufficient-inventory"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(0, availability.Sold);
        Assert.Equal(1, availability.Reserved);
        Assert.Equal(1, availability.Available);
    }

    [Fact]
    public async Task ReservationIdempotencyReplaysOriginalResponseAndRejectsChangedPayload()
    {
        await using var api = await MonolithApi.StartAsync();

        using var originalResponse = await api.ReserveAsync("reservation-retry", "reservation-idempotency", 1);
        Assert.Equal(HttpStatusCode.Created, originalResponse.StatusCode);
        var original = await ReadBody<ReservationResponse>(originalResponse);

        using var replayResponse = await api.ReserveAsync("reservation-retry", "reservation-idempotency", 1);
        Assert.Equal(HttpStatusCode.Created, replayResponse.StatusCode);
        var replay = await ReadBody<ReservationResponse>(replayResponse);
        AssertReservationsEqual(original, replay);

        using var reusedKey = await api.ReserveAsync("reservation-retry", "reservation-idempotency", 2);
        AssertError(reusedKey, HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("reservation-idempotency"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(1, availability.Reserved);
        Assert.Equal(1, availability.Available);
    }

    [Fact]
    public async Task FailedPaymentKeepsReservationAndTicketsReservedForSuccessfulRetry()
    {
        await using var api = await MonolithApi.StartAsync();
        using var created = await api.ReserveAsync("payment-failure-reservation", "payment-failure", 1);
        var reservation = await ReadBody<ReservationResponse>(created);

        using var failure = await api.PayAsync(reservation.ReservationId, "declined", simulateFailure: true);
        AssertError(failure, HttpStatusCode.PaymentRequired, "PAYMENT_FAILED");

        using var failedRetry = await api.PayAsync(reservation.ReservationId, "declined", simulateFailure: true);
        AssertError(failedRetry, HttpStatusCode.PaymentRequired, "PAYMENT_FAILED");

        using var changedPaymentInput = await api.PayAsync(reservation.ReservationId, "declined");
        AssertError(changedPaymentInput, HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");

        using var stateResponse = await api.Client.GetAsync($"/reservations/{reservation.ReservationId}");
        Assert.Equal("reserved", (await ReadBody<ReservationResponse>(stateResponse)).Status);

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("payment-failure"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(1, availability.Reserved);
        Assert.Equal(0, availability.Available);

        using var successfulPayment = await api.PayAsync(reservation.ReservationId, "approved");
        Assert.Equal(HttpStatusCode.OK, successfulPayment.StatusCode);
        Assert.Equal("confirmed", (await ReadBody<ReservationResponse>(successfulPayment)).Status);
    }

    [Fact]
    public async Task SuccessfulPaymentIsIdempotentAndCannotBeConfirmedAgainWithAnotherRequest()
    {
        await using var api = await MonolithApi.StartAsync();
        using var created = await api.ReserveAsync("payment-retry-reservation", "payment-retry", 1);
        var reservation = await ReadBody<ReservationResponse>(created);

        using var originalResponse = await api.PayAsync(reservation.ReservationId, "payment-once");
        Assert.Equal(HttpStatusCode.OK, originalResponse.StatusCode);
        var original = await ReadBody<ReservationResponse>(originalResponse);

        using var replayResponse = await api.PayAsync(reservation.ReservationId, "payment-once");
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        AssertReservationsEqual(original, await ReadBody<ReservationResponse>(replayResponse));

        using var reusedIdentity = await api.PayAsync(reservation.ReservationId, "payment-once", latencyMs: 1);
        AssertError(reusedIdentity, HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");

        using var secondPayment = await api.PayAsync(reservation.ReservationId, "another-payment");
        AssertError(secondPayment, HttpStatusCode.Conflict, "ALREADY_CONFIRMED");

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("payment-retry"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(1, availability.Sold);
        Assert.Equal(0, availability.Reserved);
        Assert.Equal(0, availability.Available);
    }

    [Fact]
    public async Task TimedOutPaymentContinuesAndIdenticalRetryReturnsCommittedOutcome()
    {
        await using var api = await MonolithApi.StartAsync(commandTimeoutMs: 50);
        using var created = await api.ReserveAsync("timeout-reservation", "payment-timeout", 1);
        var reservation = await ReadBody<ReservationResponse>(created);

        using var timeout = await api.PayAsync(reservation.ReservationId, "slow-payment", latencyMs: 250);
        AssertError(timeout, HttpStatusCode.GatewayTimeout, "COMMAND_OUTCOME_UNKNOWN");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        ReservationResponse? current = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var stateResponse = await api.Client.GetAsync($"/reservations/{reservation.ReservationId}");
            current = await ReadBody<ReservationResponse>(stateResponse);
            if (current.Status == "confirmed")
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.NotNull(current);
        Assert.Equal("confirmed", current.Status);

        using var replay = await api.PayAsync(reservation.ReservationId, "slow-payment", latencyMs: 250);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(reservation.ReservationId, (await ReadBody<ReservationResponse>(replay)).ReservationId);

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("payment-timeout"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(1, availability.Sold);
        Assert.Equal(0, availability.Reserved);
        Assert.Equal(0, availability.Available);
    }

    [Fact]
    public async Task ExpirationIsEnforcedByReadsAndPaymentAndReleasesTickets()
    {
        await using var api = await MonolithApi.StartAsync(reservationTtlSeconds: 2);
        using var created = await api.ReserveAsync("expiring-reservation", "expiration", 1);
        var reservation = await ReadBody<ReservationResponse>(created);

        var delay = reservation.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(50);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }

        using var payment = await api.PayAsync(reservation.ReservationId, "too-late");
        AssertError(payment, HttpStatusCode.Conflict, "RESERVATION_EXPIRED");

        using var reservationResponse = await api.Client.GetAsync($"/reservations/{reservation.ReservationId}");
        Assert.Equal("expired", (await ReadBody<ReservationResponse>(reservationResponse)).Status);

        using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("expiration"));
        var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
        Assert.Equal(0, availability.Reserved);
        Assert.Equal(1, availability.Available);
        Assert.Equal(0, availability.Sold);
    }

    [Fact]
    public async Task ConcurrentRequestsForLastTicketCannotOversell()
    {
        await using var api = await MonolithApi.StartAsync();

        var responses = await Task.WhenAll(
            api.ReserveAsync("last-ticket-a", "last-ticket", 1),
            api.ReserveAsync("last-ticket-b", "last-ticket", 1));
        try
        {
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
            foreach (var conflict in responses.Where(response => response.StatusCode == HttpStatusCode.Conflict))
            {
                AssertError(conflict, HttpStatusCode.Conflict, "INSUFFICIENT_INVENTORY");
            }

            using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("last-ticket"));
            var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
            Assert.Equal(1, availability.Reserved);
            Assert.Equal(0, availability.Available);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task OneThousandConcurrentReservationsForTenTicketsNeverOversells()
    {
        await using var api = await MonolithApi.StartAsync(commandTimeoutMs: 30_000, maxConnections: 1_100);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 1_000)
                .Select(index => api.ReserveAsync($"load-{index}", "concurrency-1000-for-10", 1)));
        try
        {
            Assert.Equal(10, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
            Assert.Equal(990, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
            foreach (var conflict in responses.Where(response => response.StatusCode == HttpStatusCode.Conflict))
            {
                AssertError(conflict, HttpStatusCode.Conflict, "INSUFFICIENT_INVENTORY");
            }

            var successful = responses.Where(response => response.StatusCode == HttpStatusCode.Created).ToArray();
            var ticketNumbers = new HashSet<int>();
            foreach (var response in successful)
            {
                var reservation = await ReadBody<ReservationResponse>(response);
                foreach (var ticketNumber in reservation.TicketNumbers)
                {
                    Assert.True(ticketNumbers.Add(ticketNumber), $"Ticket {ticketNumber} was assigned more than once.");
                }
            }

            Assert.Equal(10, ticketNumbers.Count);

            using var availabilityResponse = await api.Client.GetAsync(AvailabilityPath("concurrency-1000-for-10"));
            var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
            Assert.Equal(10, availability.Capacity);
            Assert.Equal(0, availability.Sold);
            Assert.Equal(10, availability.Reserved);
            Assert.Equal(0, availability.Available);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task ReservationIdempotencySurvivesServiceRestart()
    {
        var databasePath = NewDatabasePath();
        try
        {
            ReservationResponse original;
            await using (var firstRun = await MonolithApi.StartAsync(databasePath: databasePath, deleteDatabaseOnDispose: false))
            using (var created = await firstRun.ReserveAsync("durable-retry", "reservation-idempotency", 1))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                original = await ReadBody<ReservationResponse>(created);
            }

            await using var restarted = await MonolithApi.StartAsync(databasePath: databasePath, deleteDatabaseOnDispose: false);
            using var replay = await restarted.ReserveAsync("durable-retry", "reservation-idempotency", 1);
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            AssertReservationsEqual(original, await ReadBody<ReservationResponse>(replay));

            using var availabilityResponse = await restarted.Client.GetAsync(AvailabilityPath("reservation-idempotency"));
            var availability = await ReadBody<AvailabilityResponse>(availabilityResponse);
            Assert.Equal(1, availability.Reserved);
            Assert.Equal(1, availability.Available);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task InvalidConfigurationPreventsServiceStartup()
    {
        var databasePath = NewDatabasePath();
        using var process = new Process
        {
            StartInfo = CreateStartInfo(databasePath, reservationTtlSeconds: 0, commandTimeoutMs: 5_000, port: ReservePort())
        };

        try
        {
            Assert.True(process.Start());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            DeleteDatabase(databasePath);
        }
    }

    private static string AvailabilityPath(string eventId) =>
        $"/events/{eventId}/sessions/{FixtureDate}/availability";

    private static void AssertError(HttpResponseMessage response, HttpStatusCode statusCode, string reason)
    {
        Assert.Equal(statusCode, response.StatusCode);
        var error = response.Content.ReadFromJsonAsync<ApiError>(TicketingJson.Options).GetAwaiter().GetResult();
        Assert.NotNull(error);
        Assert.Equal(reason, error.Reason);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    private static void AssertReservationsEqual(ReservationResponse expected, ReservationResponse actual)
    {
        Assert.Equal(expected.ReservationId, actual.ReservationId);
        Assert.Equal(expected.EventId, actual.EventId);
        Assert.Equal(expected.Date, actual.Date);
        Assert.Equal(expected.Quantity, actual.Quantity);
        Assert.Equal(expected.TicketNumbers, actual.TicketNumbers);
        Assert.Equal(expected.ExpiresAt, actual.ExpiresAt);
        Assert.Equal(expected.Status, actual.Status);
    }

    private static async Task<T> ReadBody<T>(HttpResponseMessage response)
        where T : class =>
        await response.Content.ReadFromJsonAsync<T>(TicketingJson.Options)
        ?? throw new InvalidDataException($"Response body could not be read as {typeof(T).Name}.");

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"monolith-tests-{Guid.NewGuid():N}.db");

    private static int ReservePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static ProcessStartInfo CreateStartInfo(
        string databasePath,
        int reservationTtlSeconds,
        int commandTimeoutMs,
        int port)
    {
        var assemblyPath = typeof(Program).Assembly.Location;
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add(assemblyPath);
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add($"http://127.0.0.1:{port}");
        startInfo.Environment["DATABASE_PATH"] = databasePath;
        startInfo.Environment["RESERVATION_TTL_SECONDS"] = reservationTtlSeconds.ToString();
        startInfo.Environment["API_COMMAND_TIMEOUT_MS"] = commandTimeoutMs.ToString();
        return startInfo;
    }

    private static void DeleteDatabase(string databasePath)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var path = databasePath + suffix;
            for (var attempt = 0; attempt < 20 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException) when (attempt < 19)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    private sealed class MonolithApi : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly string _databasePath;
        private readonly bool _deleteDatabaseOnDispose;

        private MonolithApi(Process process, HttpClient client, string databasePath, bool deleteDatabaseOnDispose)
        {
            _process = process;
            Client = client;
            _databasePath = databasePath;
            _deleteDatabaseOnDispose = deleteDatabaseOnDispose;
        }

        public HttpClient Client { get; }

        public static async Task<MonolithApi> StartAsync(
            int reservationTtlSeconds = 300,
            int commandTimeoutMs = 5_000,
            int maxConnections = 20,
            string? databasePath = null,
            bool deleteDatabaseOnDispose = true)
        {
            databasePath ??= NewDatabasePath();
            var port = ReservePort();
            var process = new Process
            {
                StartInfo = CreateStartInfo(databasePath, reservationTtlSeconds, commandTimeoutMs, port)
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("The monolith service process could not be started.");
            }

            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            var handler = new SocketsHttpHandler { MaxConnectionsPerServer = maxConnections };
            var client = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(60)
            };

            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    var output = await standardOutput;
                    var error = await standardError;
                    client.Dispose();
                    process.Dispose();
                    if (deleteDatabaseOnDispose)
                    {
                        DeleteDatabase(databasePath);
                    }

                    throw new InvalidOperationException(
                        $"The monolith service exited during startup. Output: {output}{Environment.NewLine}{error}");
                }

                try
                {
                    using var response = await client.GetAsync("/openapi/v1.json");
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        return new MonolithApi(process, client, databasePath, deleteDatabaseOnDispose);
                    }
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(50);
                }
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            var startupOutput = await standardOutput;
            var startupError = await standardError;
            client.Dispose();
            process.Dispose();
            if (deleteDatabaseOnDispose)
            {
                DeleteDatabase(databasePath);
            }

            throw new TimeoutException(
                $"The monolith service did not become ready. Output: {startupOutput}{Environment.NewLine}{startupError}");
        }

        public Task<HttpResponseMessage> ReserveAsync(string key, string eventId, int quantity) =>
            ReserveAsync(key, eventId, quantity, DateOnly.Parse(FixtureDate));

        private Task<HttpResponseMessage> ReserveAsync(string key, string eventId, int quantity, DateOnly date)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/reservations")
            {
                Content = JsonContent.Create(new ReservationRequest(eventId, date, quantity), options: TicketingJson.Options)
            };
            request.Headers.Add("Idempotency-Key", key);
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> PayAsync(
            string reservationId,
            string paymentRequestId,
            int latencyMs = 0,
            bool simulateFailure = false)
        {
            var query = $"?latencyMs={latencyMs}&simulateFailure={simulateFailure.ToString().ToLowerInvariant()}";
            return Client.PostAsJsonAsync(
                $"/reservations/{reservationId}/payments{query}",
                new PaymentRequest(paymentRequestId),
                TicketingJson.Options);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }

            _process.Dispose();
            if (_deleteDatabaseOnDispose)
            {
                DeleteDatabase(_databasePath);
            }
        }
    }
}
