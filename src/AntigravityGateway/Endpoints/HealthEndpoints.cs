using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Endpoints;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health", async (
            IAgyCliRunner runner,
            IOptions<AgyProxyOptions> options,
            CancellationToken ct) =>
        {
            var cliOk = await runner.CheckHealthAsync(ct);
            var workers = runner.GetWorkerStatuses();
            return Results.Ok(new
            {
                status = cliOk ? "healthy" : "degraded",
                mode = workers.Count > 0 ? "worker-pool" : "local-cli",
                cliAvailable = cliOk,
                defaultModel = options.Value.DefaultModel,
                activeRequests = runner.ActiveRequests,
                maxConcurrentRequests = workers.Count > 0
                    ? workers.Where(w => w.Enabled).Sum(w => w.MaxConcurrentRequests)
                    : options.Value.MaxConcurrentRequests,
                authEnabled = options.Value.ApiKeys.Count > 0,
                workers
            });
        })
        .WithTags("System")
        .WithName("HealthCheck")
        .WithSummary("Health check");
    }
}
