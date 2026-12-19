using TicketingApi;

var builder = WebApplication.CreateBuilder(args);

var options = TicketingOptions.FromEnvironment();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<TicketingStore>();

var app = builder.Build();
var store = app.Services.GetRequiredService<TicketingStore>();
await store.InitializeAsync(Path.Combine(AppContext.BaseDirectory, "test-fixtures.yaml"));

app.MapOpenApiEndpoints();
app.MapReservationEndpoints();
app.MapEventSessionEndpoints();

app.Run();

public partial class Program { }
