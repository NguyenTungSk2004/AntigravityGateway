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

        app.MapGet("/v1/quota", async (
            bool? refresh,
            IAgyCliRunner runner,
            CancellationToken ct) =>
        {
            var forceRefresh = refresh == true;
            var workers = await runner.GetQuotaAsync(forceRefresh, ct);
            var statuses = runner.GetWorkerStatuses();

            return Results.Ok(new
            {
                fetchedAt = DateTimeOffset.UtcNow,
                mode = statuses.Count > 0 ? "worker-pool" : "local-cli",
                workers
            });
        })
        .WithTags("System")
        .WithName("GetQuota")
        .WithSummary("Account quota usage (agy usage --json)")
        .WithDescription("Returns real remaining quota percentages and reset times from `agy usage --json` for each enabled worker (cached for 60s; pass `?refresh=true` to bypass cache).");
    }
}
