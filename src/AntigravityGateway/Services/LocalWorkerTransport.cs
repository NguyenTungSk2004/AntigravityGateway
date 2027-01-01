using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed partial class LocalWorkerTransport : IWorkerTransport
{
    public const string LocalWorkerId = "local";

    private readonly IOptions<AgyProxyOptions> _options;
    private readonly ILogger<LocalWorkerTransport> _logger;

    public LocalWorkerTransport(IOptions<AgyProxyOptions> options, ILogger<LocalWorkerTransport> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async IAsyncEnumerable<AgyStreamEvent> StreamAsync(
        AgyWorkerOptions worker,
        AgyRunRequest request,
        int timeoutSeconds,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var opts = _options.Value;
        Process? process = null;
        var tempImageFiles = new List<string>();

        try
        {
            var workingDir = EnsureSandboxWorkingDirectory(opts.SandboxWorkingDirectory);
            var effectivePrompt = request.Prompt;

            if (request.Images is { Count: > 0 })
            {
                tempImageFiles = SaveTempImages(workingDir, request.Images);
                if (tempImageFiles.Count > 0)
                {
                    var imgNote = new StringBuilder();
                    imgNote.AppendLine(effectivePrompt);
                    imgNote.AppendLine();
                    imgNote.AppendLine("[Attached Images - inspect these files using view_file to answer the user's request]");
                    foreach (var file in tempImageFiles)
                    {
                        imgNote.AppendLine($"- {file}");
                    }
                    effectivePrompt = imgNote.ToString().Trim();
                }
            }

            var startInfo = BuildStartInfo(opts, request with { Prompt = effectivePrompt }, workingDir, timeoutSeconds);

            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start agy CLI at '{opts.CliPath}'.");
            }

            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            var inputFrame = JsonSerializer.Serialize(new
            {
                @event = "user",
                message = new { content = effectivePrompt }
            });
            await process.StandardInput.WriteLineAsync(inputFrame.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            process.StandardInput.Close();

            using var killReg = ct.Register(() => TryKillProcess(process));

            var sawResult = false;
            while (true)
            {
                string? line;
                try
                {
                    line = await process.StandardOutput.ReadLineAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    TryKillProcess(process);
                    throw;
                }

                if (line is null)
                {
                    break;
                }

                var evt = AgyStreamParser.ParseLine(line);
                if (evt is null)
                {
                    continue;
                }

                if (evt.Type == AgyEventType.Result)
                {
                    sawResult = true;
                }

                yield return evt with { WorkerId = worker.Id };
            }

            await process.WaitForExitAsync(ct);
            var stderr = await stderrTask;

            if (process.ExitCode != 0 && !sawResult)
            {
                var errMsg = string.IsNullOrWhiteSpace(stderr)
                    ? $"agy CLI exited with code {process.ExitCode}."
                    : stderr.Trim();
                _logger.LogWarning("agy CLI exited with code {ExitCode}: {Stderr}", process.ExitCode, errMsg);
                yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: errMsg, WorkerId: worker.Id);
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
                try { if (File.Exists(file)) File.Delete(file); } catch { /* ignore cleanup error */ }
            }
        }
    }

    public async Task<bool> CheckHealthAsync(AgyWorkerOptions worker, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var startInfo = new ProcessStartInfo
            {
                FileName = _options.Value.CliPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--help");

            using var proc = Process.Start(startInfo);
            if (proc is null) return false;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(AgyWorkerOptions worker, CancellationToken ct)
    {
        var results = new List<AgyModelDescriptor>();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var startInfo = new ProcessStartInfo
            {
                FileName = _options.Value.CliPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("models");

            using var proc = Process.Start(startInfo);
            if (proc is null) return results;

            var outputTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            var output = await outputTask;
            _ = await stderrTask;

            if (proc.ExitCode != 0) return results;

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
                results.Add(new AgyModelDescriptor(id, displayName));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not dynamically list models from local agy CLI; falling back to config.");
        }

        return results;
    }

    public async Task<AgyWorkerQuotaSnapshot> GetQuotaAsync(AgyWorkerOptions worker, bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var startInfo = new ProcessStartInfo
            {
                FileName = _options.Value.CliPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("usage");
            startInfo.ArgumentList.Add("--json");

            using var proc = Process.Start(startInfo);
            if (proc is null)
            {
                return AgyQuotaParser.Unavailable(worker.Id, now, $"Failed to start agy CLI at '{_options.Value.CliPath}'.");
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            var output = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
            {
                var err = string.IsNullOrWhiteSpace(stderr)
                    ? $"agy usage exited with code {proc.ExitCode}."
                    : stderr.Trim();
                return AgyQuotaParser.Unavailable(worker.Id, now, err);
            }

            return AgyQuotaParser.Parse(worker.Id, output, now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch quota from local agy CLI.");
            return AgyQuotaParser.Unavailable(worker.Id, now, ex.Message);
        }
    }

    public async Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(AgyWorkerOptions worker, int limit, CancellationToken ct)
    {
        var results = new List<AgyConversationSummary>();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var startInfo = new ProcessStartInfo
            {
                FileName = _options.Value.CliPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("conversations");
            startInfo.ArgumentList.Add("list");
            startInfo.ArgumentList.Add("--sort");
            startInfo.ArgumentList.Add("age");
            startInfo.ArgumentList.Add("--limit");
            startInfo.ArgumentList.Add(Math.Clamp(limit, 0, 200).ToString());

            using var proc = Process.Start(startInfo);
            if (proc is null) return results;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            var output = await stdoutTask;
            _ = await stderrTask;

            if (proc.ExitCode != 0) return results;

            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var match = ConversationLineRegex().Match(rawLine.TrimEnd());
                if (!match.Success) continue;

                results.Add(new AgyConversationSummary(
                    Id: match.Groups["id"].Value,
                    Size: match.Groups["size"].Value.Trim(),
                    Modified: match.Groups["modified"].Value.Trim(),
                    Status: match.Groups["status"].Value.Trim(),
                    Title: match.Groups["title"].Value.Trim(),
                    WorkerId: worker.Id));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list local agy conversations.");
        }

        return results;
    }

    public async Task<bool> DeleteConversationAsync(AgyWorkerOptions worker, string conversationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !SafeConversationIdRegex().IsMatch(conversationId))
        {
            return false;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var startInfo = new ProcessStartInfo
            {
                FileName = _options.Value.CliPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("conversations");
            startInfo.ArgumentList.Add("clean");
            startInfo.ArgumentList.Add("--yes");
            startInfo.ArgumentList.Add(conversationId.Trim());

            using var proc = Process.Start(startInfo);
            if (proc is null) return false;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete local agy conversation {ConversationId}.", conversationId);
            return false;
        }
    }

    public async Task<GeneratedImageData?> GetGeneratedImageAsync(
        AgyWorkerOptions worker,
        string? responseText,
        string? conversationId,
        CancellationToken ct)
    {
        var imagePath = ResolveGeneratedImagePath(responseText, conversationId);
        if (imagePath is null || !File.Exists(imagePath))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(imagePath, ct);
        var ext = Path.GetExtension(imagePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        return new GeneratedImageData(bytes, ext);
    }

    internal static string? ExtractImagePathFromResponse(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return null;
        }

        var matches = ImageFilePathRegex().Matches(responseText);
        if (matches.Count == 0)
        {
            return null;
        }

        return matches[^1].Value.Trim().Trim('`', '"', '\'');
    }

    private static string? ResolveGeneratedImagePath(string? responseText, string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(responseText))
        {
            var matches = ImageFilePathRegex().Matches(responseText);
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var candidate = matches[i].Value.Trim().Trim('`', '"', '\'');
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var brainDir = Path.Combine(userProfile, ".gemini", "antigravity-cli", "brain", conversationId);
            if (Directory.Exists(brainDir))
            {
                var latest = Directory.EnumerateFiles(brainDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();

                if (latest is not null)
                {
                    return latest;
                }
            }
        }

        return null;
    }

    private static List<string> SaveTempImages(string workingDir, IReadOnlyList<ImageAttachment> images)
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

    private static ProcessStartInfo BuildStartInfo(
        AgyProxyOptions opts,
        AgyRunRequest request,
        string workingDir,
        int timeoutSeconds)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = opts.CliPath,
            WorkingDirectory = workingDir,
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

        if (opts.UseSandboxFlag)
        {
            startInfo.ArgumentList.Add("--sandbox");
        }

        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(request.Model);
        }

        if (AgyWorkerAgent.LeanAgent.IsKnown(request.Agent))
        {
            AgyWorkerAgent.LeanAgent.Install(workingDir);
            startInfo.ArgumentList.Add("--agent");
            startInfo.ArgumentList.Add(request.Agent!);
        }

        if (!string.IsNullOrWhiteSpace(request.ConversationId))
        {
            startInfo.ArgumentList.Add("--conversation");
            startInfo.ArgumentList.Add(request.ConversationId);
        }

        if (!string.IsNullOrWhiteSpace(request.JsonSchema))
        {
            startInfo.ArgumentList.Add("--json-schema");
            startInfo.ArgumentList.Add(request.JsonSchema);
        }

        startInfo.ArgumentList.Add("--print-timeout");
        startInfo.ArgumentList.Add($"{timeoutSeconds}s");

        return startInfo;
    }

    private static string EnsureSandboxWorkingDirectory(string configuredPath)
    {
        var fullPath = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configuredPath));

        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    private static void TryKillProcess(Process process)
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

    [GeneratedRegex(@"^(?<id>[0-9a-fA-F\-]{8,64})\s+(?<size>\d+(?:\.\d+)?\s*(?:B|KB|MB|GB))\s+(?<modified>\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s+(?<status>\S+)\s+(?<title>.+)$")]
    private static partial Regex ConversationLineRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9\-]{8,64}$")]
    private static partial Regex SafeConversationIdRegex();

    [GeneratedRegex(@"(?:[a-zA-Z]:\\|/)[^\r\n""'`<>|*?\t]+\.(?:png|jpg|jpeg|webp)", RegexOptions.IgnoreCase)]
    private static partial Regex ImageFilePathRegex();
}
