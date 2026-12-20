using Microsoft.Extensions.Hosting;

namespace EventDriven.Infrastructure;

public sealed class OutboxDispatcher(
    SqliteEventTicketingStore store,
    IEventPublisher publisher) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var messages = await store.ReadPendingOutboxAsync(stoppingToken);
            foreach (var message in messages)
            {
                await publisher.PublishAsync(message, stoppingToken);
                await store.MarkOutboxPublishedAsync(message.MessageId, stoppingToken);
            }

            if (messages.Count == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
        }
    }
}
