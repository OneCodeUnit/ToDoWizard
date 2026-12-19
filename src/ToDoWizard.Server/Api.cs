using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

namespace ToDoWizard.Server;

internal static class Api
{
    public static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);

    public static async ValueTask<object?> ValidateCsrfAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) &&
            !await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http))
        {
            return Error(400, "invalid_csrf");
        }
        return await next(context);
    }

    public static bool TryPosition(string text, out long position) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out position) &&
        position.ToString(CultureInfo.InvariantCulture) == text;
}

internal sealed class DatabaseHealthCheck(ServerDb db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken) ||
            (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
        {
            return HealthCheckResult.Unhealthy();
        }
        return HealthCheckResult.Healthy();
    }
}
