namespace AgyWorkerAgent;

/// <summary>
/// Custom <c>agy</c> agent without the default system prompt and tools. They cost about 13K input tokens in every new
/// conversation (424 with this agent, measured 2026-12-25), and plain chat requests never use them.
/// Without the brief reasoning instruction the model thinks about ten times longer, which doubles the output tokens.
/// Compiled into both the worker and the gateway, which runs the CLI itself in local mode.
/// </summary>
public static class LeanAgent
{
    public const string Name = "gateway-chat";

    private const string Definition = """
        ---
        name: gateway-chat
        description: Text-only assistant used by AntigravityGateway.
        excludeDefaultComponents: true
        tools: []
        mainAgent: true
        subagent: false
        ---

        You are a helpful AI assistant. Follow the instructions in the user message and respond with text only.

        Keep internal reasoning brief: decide quickly, do not draft, count or double-check in your reasoning. Write the answer directly.
        """;

    /// <summary>Writes the agent definition where the CLI discovers it, relative to its working directory.</summary>
    public static void Install(string workingDirectory)
    {
        var directory = Path.Combine(workingDirectory, ".agents", "agents");
        var path = Path.Combine(directory, $"{Name}.md");
        var content = Definition.ReplaceLineEndings("\n") + "\n";
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return;
        }

        Directory.CreateDirectory(directory);
        // Move into place so a CLI process starting right now never reads a partial file.
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporaryPath, content);
        File.Move(temporaryPath, path, overwrite: true);
    }
}
