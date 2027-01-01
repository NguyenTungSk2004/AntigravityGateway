using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyWorkerAgent;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);

var cliPath = Environment.GetEnvironmentVariable("AGY_CLI_PATH") ?? "agy";
var workDir = Environment.GetEnvironmentVariable("AGY_WORKDIR") ?? Path.Combine(AppContext.BaseDirectory, "sandbox-cwd");
var useSandboxFlag = !string.Equals(Environment.GetEnvironmentVariable("AGY_USE_SANDBOX_FLAG"), "false", StringComparison.OrdinalIgnoreCase);
var workerSecret = Environment.GetEnvironmentVariable("WORKER_SECRET");

Directory.CreateDirectory(workDir);
LeanAgent.Install(workDir);

var app = builder.Build();

var activeRequests = 0;
var healthCacheLock = new SemaphoreSlim(1, 1);
var cachedHealthOk = false;
string? cachedAgyVersion = null;
var healthCacheExpiry = DateTimeOffset.MinValue;
var usageCacheLock = new SemaphoreSlim(1, 1);
string? cachedUsageJson = null;
var usageCacheExpiry = DateTimeOffset.MinValue;

// Optional shared secret authentication for /internal/* endpoints
if (!string.IsNullOrWhiteSpace(workerSecret))
{
    var expectedBytes = Encoding.UTF8.GetBytes(workerSecret);
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase))
        {
            if (!context.Request.Headers.TryGetValue("X-Worker-Secret", out var provided) ||
                string.IsNullOrEmpty(provided))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Missing X-Worker-Secret header." });
                return;
            }

            var providedBytes = Encoding.UTF8.GetBytes(provided.ToString());
            if (providedBytes.Length != expectedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Invalid X-Worker-Secret." });
                return;
            }
        }

        await next();
    });
}

app.MapGet("/internal/health", async (CancellationToken ct) =>
{
    if (DateTimeOffset.UtcNow >= healthCacheExpiry)
    {
        await healthCacheLock.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow >= healthCacheExpiry)
            {
                var (ok, output) = await RunQuickCliAsync(cliPath, ["--version"], TimeSpan.FromSeconds(5), ct);
                if (!ok)
                {
                    (ok, _) = await RunQuickCliAsync(cliPath, ["--help"], TimeSpan.FromSeconds(5), ct);
                }

                cachedHealthOk = ok;
                cachedAgyVersion = ok ? output.Trim().Split('\n').FirstOrDefault()?.Trim() : null;
                healthCacheExpiry = DateTimeOffset.UtcNow.AddSeconds(10);
            }
        }
        finally
        {
            healthCacheLock.Release();
        }
    }

    return Results.Ok(new
    {
        ok = cachedHealthOk,
        activeRequests = Volatile.Read(ref activeRequests),
        agyVersion = cachedAgyVersion
    });
});

app.MapGet("/internal/usage", async (bool? refresh, CancellationToken ct) =>
{
    var forceRefresh = refresh == true;
    if (forceRefresh || cachedUsageJson is null || DateTimeOffset.UtcNow >= usageCacheExpiry)
    {
        await usageCacheLock.WaitAsync(ct);
        try
        {
            if (forceRefresh || cachedUsageJson is null || DateTimeOffset.UtcNow >= usageCacheExpiry)
            {
                var (ok, output) = await RunQuickCliAsync(cliPath, ["usage", "--json"], TimeSpan.FromSeconds(15), ct);
                if (!ok || string.IsNullOrWhiteSpace(output))
                {
                    return Results.Json(
                        new { error = string.IsNullOrWhiteSpace(output) ? "agy usage returned empty output." : output.Trim() },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                cachedUsageJson = output.Trim();
                usageCacheExpiry = DateTimeOffset.UtcNow.AddSeconds(60);
            }
        }
        finally
        {
            usageCacheLock.Release();
        }
    }

    return Results.Content(cachedUsageJson, "application/json; charset=utf-8");
});

app.MapPost("/internal/stream", async (HttpContext context, WorkerStreamRequest req, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Prompt))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = "'prompt' is required." }, ct);
        return;
    }

    var timeoutSeconds = Math.Max(5, req.TimeoutSeconds ?? 120);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
    var effectiveCt = linkedCts.Token;

    Interlocked.Increment(ref activeRequests);
    Process? process = null;
    var tempImageFiles = new List<string>();

    try
    {
        var effectivePrompt = req.Prompt;
        if (req.Images is { Count: > 0 })
        {
            tempImageFiles = SaveTempImages(workDir, req.Images);
            if (tempImageFiles.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine(effectivePrompt);
                sb.AppendLine();
                sb.AppendLine("[Attached Images - inspect these files using view_file to answer the user's request]");
                foreach (var file in tempImageFiles)
                {
                    sb.AppendLine($"- {file}");
                }
                effectivePrompt = sb.ToString().Trim();
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("--input-format");
        startInfo.ArgumentList.Add("stream-json");
        startInfo.ArgumentList.Add("--output-format");
        startInfo.ArgumentList.Add("stream-json");
        startInfo.ArgumentList.Add("--disable-slash-commands");

        if (useSandboxFlag)
        {
            startInfo.ArgumentList.Add("--sandbox");
        }

        if (!string.IsNullOrWhiteSpace(req.Model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(req.Model);
        }

        if (LeanAgent.IsKnown(req.Agent))
        {
            startInfo.ArgumentList.Add("--agent");
            startInfo.ArgumentList.Add(req.Agent!);
        }

        if (!string.IsNullOrWhiteSpace(req.ConversationId))
        {
            startInfo.ArgumentList.Add("--conversation");
            startInfo.ArgumentList.Add(req.ConversationId);
        }

        if (!string.IsNullOrWhiteSpace(req.JsonSchema))
        {
            startInfo.ArgumentList.Add("--json-schema");
            startInfo.ArgumentList.Add(req.JsonSchema);
        }

        startInfo.ArgumentList.Add("--print-timeout");
        startInfo.ArgumentList.Add($"{timeoutSeconds}s");

        process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsJsonAsync(new { error = $"Failed to start agy CLI at '{cliPath}'." }, ct);
            return;
        }

        // Disable response buffering so NDJSON lines flush immediately
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var inputFrame = JsonSerializer.Serialize(new
        {
            @event = "user",
            message = new { content = effectivePrompt }
        });
        await process.StandardInput.WriteLineAsync(inputFrame.AsMemory(), effectiveCt);
        await process.StandardInput.FlushAsync(effectiveCt);
        process.StandardInput.Close();

        using var killReg = effectiveCt.Register(() => TryKillProcess(process));

        var sawResult = false;
        while (true)
        {
            string? line;
            try
            {
                line = await process.StandardOutput.ReadLineAsync(effectiveCt);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                break;
            }

            if (line is null)
            {
                break;
            }

            if (line.Contains("\"event\":\"result\"", StringComparison.Ordinal) ||
                line.Contains("\"event\": \"result\"", StringComparison.Ordinal))
            {
                sawResult = true;
            }

            await context.Response.WriteAsync(line + "\n", effectiveCt);
            await context.Response.Body.FlushAsync(effectiveCt);
        }

        if (!effectiveCt.IsCancellationRequested)
        {
            await process.WaitForExitAsync(effectiveCt);
            var stderr = await stderrTask;

            if (process.ExitCode != 0 && !sawResult)
            {
                var errMsg = string.IsNullOrWhiteSpace(stderr)
                    ? $"agy CLI exited with code {process.ExitCode}."
                    : stderr.Trim();

                var errFrame = JsonSerializer.Serialize(new { @event = "error", message = errMsg });
                await context.Response.WriteAsync(errFrame + "\n", effectiveCt);
                await context.Response.Body.FlushAsync(effectiveCt);
            }
        }
    }
    finally
    {
        if (process is not null)
        {
            TryKillProcess(process);
            process.Dispose();
        }

        foreach (var file in tempImageFiles)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { /* ignore */ }
        }

        Interlocked.Decrement(ref activeRequests);
    }
});

app.MapGet("/internal/models", async (CancellationToken ct) =>
{
    var (ok, output) = await RunQuickCliAsync(cliPath, ["models"], TimeSpan.FromSeconds(10), ct);
    var models = new List<WorkerModelItem>();
    if (ok)
    {
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line.Split('\t', 2, StringSplitOptions.TrimEntries);
            var id = parts[0];
            if (string.IsNullOrWhiteSpace(id) || id.Contains(' '))
            {
                continue;
            }

            var displayName = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : id;
            models.Add(new WorkerModelItem(id, displayName));
        }
    }

    return Results.Ok(new { models });
});

app.MapGet("/internal/conversations", async (int? limit, CancellationToken ct) =>
{
    var clamped = Math.Clamp(limit ?? 50, 0, 200);
    var (ok, output) = await RunQuickCliAsync(
        cliPath,
        ["conversations", "list", "--sort", "age", "--limit", clamped.ToString()],
        TimeSpan.FromSeconds(10),
        ct);

    var conversations = new List<WorkerConversationItem>();
    if (ok)
    {
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = WorkerRegexes.ConversationLine().Match(rawLine.TrimEnd());
            if (!match.Success) continue;

            conversations.Add(new WorkerConversationItem(
                Id: match.Groups["id"].Value,
                Size: match.Groups["size"].Value.Trim(),
                Modified: match.Groups["modified"].Value.Trim(),
                Status: match.Groups["status"].Value.Trim(),
                Title: match.Groups["title"].Value.Trim()));
        }
    }

    return Results.Ok(new { conversations });
});

app.MapDelete("/internal/conversations/{conversationId}", async (string conversationId, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(conversationId) || !WorkerRegexes.SafeConversationId().IsMatch(conversationId))
    {
        return Results.BadRequest(new { error = "Invalid conversationId." });
    }

    var (ok, _) = await RunQuickCliAsync(
        cliPath,
        ["conversations", "clean", "--yes", conversationId.Trim()],
        TimeSpan.FromSeconds(10),
        ct);

    return ok ? Results.NoContent() : Results.NotFound();
});

app.MapGet("/internal/conversations/{conversationId}/image", async (
    string conversationId,
    string? path,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(conversationId) || !WorkerRegexes.SafeConversationId().IsMatch(conversationId))
    {
        return Results.BadRequest(new { error = "Invalid conversationId." });
    }

    var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var brainRoot = Path.GetFullPath(Path.Combine(userProfile, ".gemini", "antigravity-cli", "brain"));
    var brainConvDir = Path.GetFullPath(Path.Combine(brainRoot, conversationId.Trim()));

    string? resolvedFile = null;

    if (!string.IsNullOrWhiteSpace(path))
    {
        var candidate = Path.GetFullPath(path.Trim());
        if (candidate.StartsWith(brainRoot, StringComparison.Ordinal) &&
            IsSupportedImageExtension(candidate) &&
            File.Exists(candidate))
        {
            resolvedFile = candidate;
        }
    }

    if (resolvedFile is null && Directory.Exists(brainConvDir))
    {
        resolvedFile = Directory.EnumerateFiles(brainConvDir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(IsSupportedImageExtension)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    if (resolvedFile is null)
    {
        return Results.NotFound();
    }

    var bytes = await File.ReadAllBytesAsync(resolvedFile, ct);
    var contentType = Path.GetExtension(resolvedFile).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "image/png"
    };

    return Results.File(bytes, contentType, Path.GetFileName(resolvedFile));
});

app.Run();

static async Task<(bool Ok, string Stdout)> RunQuickCliAsync(
    string cliPath,
    IReadOnlyList<string> args,
    TimeSpan timeout,
    CancellationToken ct)
{
    try
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(startInfo);
        if (proc is null)
        {
            return (false, string.Empty);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        await proc.WaitForExitAsync(timeoutCts.Token);
        var stdout = await stdoutTask;
        _ = await stderrTask;
        return (proc.ExitCode == 0, stdout);
    }
    catch
    {
        return (false, string.Empty);
    }
}

static List<string> SaveTempImages(string workingDir, IReadOnlyList<WorkerImageAttachment> images)
{
    var saved = new List<string>();
    var uploadDir = Path.Combine(workingDir, "_uploads");
    Directory.CreateDirectory(uploadDir);

    foreach (var img in images)
    {
        try
        {
            var rawBase64 = img.Base64Data;
            var commaIdx = rawBase64.IndexOf(',');
            if (rawBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIdx >= 0)
            {
                rawBase64 = rawBase64[(commaIdx + 1)..];
            }

            var bytes = Convert.FromBase64String(rawBase64);
            var ext = img.MimeType.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                _ => ".png"
            };

            var filePath = Path.Combine(uploadDir, $"{Guid.NewGuid():N}{ext}");
            File.WriteAllBytes(filePath, bytes);
            saved.Add(filePath);
        }
        catch
        {
            // Skip invalid base64 payloads
        }
    }

    return saved;
}

static bool IsSupportedImageExtension(string filePath) =>
    filePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
    filePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
    filePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
    filePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

static void TryKillProcess(Process process)
{
    try
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
    }
    catch
    {
        // Ignore race conditions when process has already exited
    }
}

public sealed record WorkerImageAttachment(string MimeType, string Base64Data);

public sealed record WorkerStreamRequest(
    string Prompt,
    string? Model = null,
    string? ConversationId = null,
    string? JsonSchema = null,
    int? TimeoutSeconds = null,
    IReadOnlyList<WorkerImageAttachment>? Images = null,
    string? Agent = null);

public sealed record WorkerModelItem(string Id, string DisplayName);

public sealed record WorkerConversationItem(string Id, string Size, string Modified, string Status, string Title);

internal static partial class WorkerRegexes
{
    [GeneratedRegex(@"^(?<id>[0-9a-fA-F\-]{8,64})\s+(?<size>\d+(?:\.\d+)?\s*(?:B|KB|MB|GB))\s+(?<modified>\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s+(?<status>\S+)\s+(?<title>.+)$")]
    public static partial Regex ConversationLine();

    [GeneratedRegex(@"^[a-zA-Z0-9\-]{8,64}$")]
    public static partial Regex SafeConversationId();
}
