using System.Text.RegularExpressions;

namespace AntigravityGateway.Options;

public sealed partial class AgyProxyOptions
{
    public const string SectionName = "AgyProxy";

    public string CliPath { get; set; } = "agy";
    public string DefaultModel { get; set; } = "gemini-4-hydrogen-medium";
    public List<string> AvailableModels { get; set; } =
    [
        "gemini-4-neon-high",
        "gemini-4-neon-medium",
        "gemini-4-neon-low",
        "gemini-4-carbon-high",
        "gemini-4-carbon-medium",
        "gemini-4-carbon-low",
        "gemini-4-hydrogen-high",
        "gemini-4-hydrogen-medium",
        "gemini-4-hydrogen-low"
    ];

    /// <summary>
    /// Optional list of API keys protecting this proxy.
    /// When empty, authentication is bypassed (convenient for localhost development).
    /// </summary>
    public List<string> ApiKeys { get; set; } = [];

    public List<string> AllowedOrigins { get; set; } = ["*"];
    public string SandboxWorkingDirectory { get; set; } = "sandbox-cwd";
    public int MaxConcurrentRequests { get; set; } = 4;
    public int RequestTimeoutSeconds { get; set; } = 600;
    public bool UseSandboxFlag { get; set; } = true;
    public string ChatOnlySystemPrompt { get; set; } =
        "You are a helpful AI assistant. Respond with text only. Do not attempt to read/write files or execute shell commands.";

    /// <summary>
    /// Enables routing requests through the configured HTTP worker pool (Docker/remote AgyWorkerAgent instances).
    /// Set to false to force running agy CLI directly on the host machine without removing the Workers configuration.
    /// </summary>
    public bool UseWorkerPool { get; set; } = true;

    /// <summary>
    /// Optional pool of remote/container HTTP workers (AgyWorkerAgent).
    /// When empty (or when UseWorkerPool is false), AntigravityGateway runs agy CLI locally on the host.
    /// </summary>
    public List<AgyWorkerOptions> Workers { get; set; } = [];
    public int QuotaCooldownSeconds { get; set; } = 120;
    public int ErrorCooldownSeconds { get; set; } = 30;
    public int MaxFailoverAttempts { get; set; } = 3;
    public bool FallbackOnPinnedWorkerQuota { get; set; } = false;

    /// <summary>
    /// Automatically maps matching stateless OpenAI/Gemini message prefixes to existing agy conversations
    /// so only new delta messages are sent on the same account. Full context is sent only on failover.
    /// </summary>
    public bool EnableAutoConversationDelta { get; set; } = true;

    /// <summary>
    /// Maximum number of conversation prefix entries retained in memory for auto-session matching.
    /// </summary>
    public int AutoConversationMaxEntries { get; set; } = 500;

    /// <summary>
    /// Passes OpenAI <c>json_schema</c> and Gemini <c>responseSchema</c> to <c>agy --json-schema</c> instead of describing
    /// the schema in the prompt. Off by default: measured on
    /// 2026-12-25, the CLI made a second model call to force its "finish" tool, resending the whole context,
    /// and the response text contained the plain answer followed by the JSON.
    /// </summary>
    public bool EnableJsonSchemaResponseFormat { get; set; }

    /// <summary>
    /// Runs requests on custom agents that have only the tools they need and no default system prompt.
    /// Saves about 13K input tokens per model call. See <see cref="AgyWorkerAgent.LeanAgent"/>.
    /// </summary>
    public bool UseLeanChatAgent { get; set; } = true;

    /// <summary>Agent for a chat request, or null when the CLI default has to run it.</summary>
    public string? SelectChatAgent(bool hasImages, string? cliJsonSchema = null) =>
        // The CLI enforces schemas with a finish tool that lean agents do not have.
        !UseLeanChatAgent || cliJsonSchema is not null
            ? null
            : hasImages ? AgyWorkerAgent.LeanAgent.Vision : AgyWorkerAgent.LeanAgent.Chat;

    public string NormalizeModelName(string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
        {
            return DefaultModel;
        }

        var trimmed = requestedModel.Trim();
        if (trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["models/".Length..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return DefaultModel;
        }

        if (!SafeModelNameRegex().IsMatch(trimmed))
        {
            throw new ArgumentException($"Invalid model name '{requestedModel}'.", nameof(requestedModel));
        }

        return trimmed;
    }

    [GeneratedRegex(@"^[a-zA-Z0-9._\-]{1,128}$")]
    private static partial Regex SafeModelNameRegex();
}

public sealed class AgyWorkerOptions
{
    public string Id { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string? ApiSecret { get; set; }
    public int MaxConcurrentRequests { get; set; } = 2;
    public bool Enabled { get; set; } = true;
}
