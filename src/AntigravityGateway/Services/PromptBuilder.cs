using System.Text;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed class PromptBuilder(IOptions<AgyProxyOptions> options)
{
    public string BuildFromGeminiRequest(GeminiGenerateContentRequest request)
    {
        var sb = new StringBuilder();

        var contents = request.Contents ?? [];
        if (contents.Count == 1 && IsUserOrEmptyRole(contents[0].Role))
        {
            sb.AppendLine(ExtractPartsText(contents[0].Parts));
        }
        else if (contents.Count > 0)
        {
            var latestUser = contents.LastOrDefault(c => IsUserOrEmptyRole(c.Role));
            var titleSeed = ExtractPartsText(latestUser?.Parts);
            if (!string.IsNullOrWhiteSpace(titleSeed))
            {
                sb.AppendLine(titleSeed);
                sb.AppendLine();
            }

            sb.AppendLine("[Conversation]");
            foreach (var content in contents)
            {
                var role = string.IsNullOrWhiteSpace(content.Role) ? "user" : content.Role.Trim().ToLowerInvariant();
                var label = role == "model" ? "Assistant" : "User";
                var text = ExtractPartsText(content.Parts);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.AppendLine($"{label}: {text}");
                }
            }
            sb.AppendLine();
            sb.AppendLine("Respond as Assistant to the latest User message.");
        }

        var sysInstruction = request.SystemInstruction ?? request.SystemInstructionSnake;
        var sysText = ExtractPartsText(sysInstruction?.Parts);
        if (!string.IsNullOrWhiteSpace(sysText))
        {
            sb.AppendLine();
            sb.AppendLine("[System Instruction]");
            sb.AppendLine(sysText);
        }

        if (request.GenerationConfig is { } cfg)
        {
            if (string.Equals(cfg.ResponseMimeType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine();
                sb.AppendLine("[Output Format]");
                sb.AppendLine("Return strictly valid JSON only, without markdown code fences or extra commentary.");
            }

            if (cfg.StopSequences is { Count: > 0 })
            {
                sb.AppendLine();
                sb.AppendLine($"[Stop Sequences]: {string.Join(", ", cfg.StopSequences)}");
            }
        }

        AppendSafetyFooter(sb);
        return sb.ToString().Trim();
    }

    public static List<ImageAttachment> ExtractGeminiImages(GeminiGenerateContentRequest request)
    {
        var images = new List<ImageAttachment>();
        if (request.Contents is null) return images;

        foreach (var content in request.Contents)
        {
            if (content.Parts is null) continue;
            foreach (var part in content.Parts)
            {
                var inline = part.InlineData ?? part.InlineDataSnake;
                if (inline is not null && !string.IsNullOrWhiteSpace(inline.Data))
                {
                    images.Add(new ImageAttachment(inline.ResolvedMimeType, inline.Data.Trim()));
                }
            }
        }

        return images;
    }

    public string BuildFromOpenAiRequest(OpenAiChatCompletionRequest request)
    {
        var sb = new StringBuilder();
        AppendSafetyHeader(sb);

        var messages = request.Messages ?? [];
        var systemParts = messages
            .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.GetTextContent())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        if (systemParts.Count > 0)
        {
            sb.AppendLine("[System Instruction]");
            sb.AppendLine(string.Join("\n", systemParts));
            sb.AppendLine();
        }

        var nonSystem = messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (nonSystem.Count == 1 && string.Equals(nonSystem[0].Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(nonSystem[0].GetTextContent());
        }
        else if (nonSystem.Count > 0)
        {
            sb.AppendLine("[Conversation]");
            foreach (var msg in nonSystem)
            {
                var label = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                    ? "Assistant"
                    : "User";
                var text = msg.GetTextContent();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.AppendLine($"{label}: {text}");
                }
            }
            sb.AppendLine();
            sb.Append("Respond as Assistant to the latest User message.");
        }

        return sb.ToString().Trim();
    }

    public string BuildForNativeMessage(string message, string? systemInstruction = null, bool isNewConversation = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine(message.Trim());
        if (isNewConversation)
        {
            if (!string.IsNullOrWhiteSpace(systemInstruction))
            {
                sb.AppendLine();
                sb.AppendLine("[System Instruction]");
                sb.AppendLine(systemInstruction.Trim());
            }
            AppendSafetyFooter(sb);
        }

        return sb.ToString().Trim();
    }

    public static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Standard ~4 characters per token heuristic
        return Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));
    }

    private void AppendSafetyFooter(StringBuilder sb)
    {
        var safety = options.Value.ChatOnlySystemPrompt;
        if (!string.IsNullOrWhiteSpace(safety))
        {
            sb.AppendLine();
            sb.AppendLine("[Policy]");
            sb.AppendLine(safety.Trim());
        }
    }

    private void AppendSafetyHeader(StringBuilder sb) => AppendSafetyFooter(sb);

    private static bool IsUserOrEmptyRole(string? role) =>
        string.IsNullOrWhiteSpace(role) || string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);

    public static string ExtractPartsText(IReadOnlyList<GeminiPart>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return string.Empty;
        }

        return string.Join("\n", parts.Where(p => !string.IsNullOrEmpty(p.Text)).Select(p => p.Text));
    }
}
