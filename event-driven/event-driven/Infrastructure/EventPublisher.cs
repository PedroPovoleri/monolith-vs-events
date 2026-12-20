namespace EventDriven.Infrastructure;

public sealed record OutboxMessage(
    long MessageId,
    string EventId,
    string SessionDate,
    long Revision,
    string EventType,
    string Payload);

public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}

public sealed class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        logger.LogInformation(
            "Published event {EventType} for {EventId}/{SessionDate} at revision {Revision}: {Payload}",
            message.EventType,
            message.EventId,
            message.SessionDate,
            message.Revision,
            message.Payload);
        return Task.CompletedTask;
    }
}
