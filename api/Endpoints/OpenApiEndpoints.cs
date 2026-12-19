namespace TicketingApi;

public static class OpenApiEndpoints
{
    public static WebApplication MapOpenApiEndpoints(this WebApplication app)
    {
        app.MapGet("/openapi.yaml", HandleGetOpenApiAsync);
        return app;
    }

    private static async Task<IResult> HandleGetOpenApiAsync()
    {
        var specification = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "openapi.yaml"));
        return Results.Text(specification, "application/yaml");
    }
}
