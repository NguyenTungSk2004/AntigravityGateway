namespace AgyWorkerAgent;

/// <summary>
/// Custom <c>agy</c> agents without the default system prompt and tools. Those cost about 13K input tokens in every model
/// call (424 with the chat agent, measured 2026-12-25). Each agent has only the tools its kind of request needs: reading
/// one image dropped from 27.8K to 6K input tokens, creating one takes 2.6K (measured 2026-12-31).
/// Without the brief reasoning instruction the model thinks about ten times longer, which doubles the output tokens.
/// Compiled into both the worker and the gateway, which runs the CLI itself in local mode.
/// </summary>
public static class LeanAgent
{
    /// <summary>Answers text requests; has no tools.</summary>
    public const string Chat = "gateway-chat";

    /// <summary>Answers requests with attached images.</summary>
    public const string Vision = "gateway-vision";

    /// <summary>Creates and edits images.</summary>
    public const string Image = "gateway-image";

    private static readonly Dictionary<string, (string Tools, string Role)> Agents = new()
    {
        [Chat] = ("", "You are a helpful AI assistant. Follow the instructions in the user message and respond with text only."),
        [Vision] = ("view_file", "You are a helpful AI assistant. Open every attached image with view_file, all in one step, then follow the instructions in the user message and respond with text only."),
        [Image] = ("generate_image", "You create or edit images with the generate_image tool. Afterwards reply with only the path of the saved file.")
    };

    private static readonly Lock InstallLock = new();

    /// <summary>True for an agent defined here. Anything else must not reach the CLI command line.</summary>
    public static bool IsKnown(string? name) => name is not null && Agents.ContainsKey(name);

    /// <summary>Writes the agent definitions where the CLI discovers them, relative to its working directory.</summary>
    public static void Install(string workingDirectory)
    {
        // Windows refuses to replace a file that a concurrent request is reading.
        using var _ = InstallLock.EnterScope();
        foreach (var (name, (tools, role)) in Agents)
        {
            Install(workingDirectory, name, $"""
                ---
                name: {name}
                description: Assistant used by AntigravityGateway.
                excludeDefaultComponents: true
                tools: [{tools}]
                mainAgent: true
                subagent: false
                ---

                {role}

                Keep internal reasoning brief: decide quickly, do not draft, count or double-check in your reasoning. Write the answer directly.
                """);
        }
    }

    private static void Install(string workingDirectory, string name, string definition)
    {
        var directory = Path.Combine(workingDirectory, ".agents", "agents");
        var path = Path.Combine(directory, $"{name}.md");
        var content = definition.ReplaceLineEndings("\n") + "\n";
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
