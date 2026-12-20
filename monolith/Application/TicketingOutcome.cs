namespace Monolith.Application;

public sealed record TicketingFailure(string Reason, string Message);

public sealed record TicketingOutcome<T>(T? Value, TicketingFailure? Failure)
    where T : class
{
    public bool Succeeded => Failure is null;

    public static TicketingOutcome<T> Success(T value) => new(value, null);

    public static TicketingOutcome<T> Failed(string reason, string message) =>
        new(null, new TicketingFailure(reason, message));
}
