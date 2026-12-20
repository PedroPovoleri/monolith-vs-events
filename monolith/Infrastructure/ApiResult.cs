namespace Monolith.Infrastructure;

internal sealed record ApiResult(int StatusCode, object Body)
{
    public static ApiResult Error(int statusCode, string reason, string message) =>
        new(statusCode, new ApiError(reason, message));
}
