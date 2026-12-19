namespace Monolith;

public sealed record TicketingOptions(
    int ReservationTtlSeconds,
    int ApiCommandTimeoutMs,
    string DatabasePath)
{
    public static TicketingOptions FromEnvironment()
    {
        var ttlSeconds = ReadPositiveInteger("RESERVATION_TTL_SECONDS", 300);
        var commandTimeoutMs = ReadPositiveInteger("API_COMMAND_TIMEOUT_MS", 5000);
        var databasePath = Environment.GetEnvironmentVariable("DATABASE_PATH");

        if (string.IsNullOrWhiteSpace(databasePath))
        {
            var localDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localDataPath))
            {
                localDataPath = Path.GetTempPath();
            }

            databasePath = Path.Combine(localDataPath, "MonolithVsEvents", "monolith.db");
        }

        if (databasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("DATABASE_PATH must point to a persistent SQLite file.");
        }

        var fullDatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullDatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return new TicketingOptions(ttlSeconds, commandTimeoutMs, fullDatabasePath);
    }

    private static int ReadPositiveInteger(string name, int defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, out var parsed) || parsed < 1)
        {
            throw new InvalidOperationException($"{name} must be a positive integer.");
        }

        return parsed;
    }
}
