using Monolith;
using Monolith.Application;
using Monolith.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
var options = TicketingOptions.FromEnvironment();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<SqliteTicketingStorage>();
builder.Services.AddSingleton<ITicketingStorage>(services =>
    services.GetRequiredService<SqliteTicketingStorage>());
builder.Services.AddSingleton<ITicketingService, TicketingService>();

var app = builder.Build();
var storage = app.Services.GetRequiredService<SqliteTicketingStorage>();
await storage.InitializeAsync(Path.Combine(AppContext.BaseDirectory, "test-fixtures.yaml"));

app.MapOpenApi();
app.MapReservationEndpoints();
app.MapEventSessionEndpoints();

app.Run();

public partial class Program { }
