using System.Text;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using Microsoft.Extensions.Options;

namespace AntigravityGateway.Services;

public sealed class PromptBuilder(IOptions<AgyProxyOptions> options)
{
    public string BuildFromGeminiRequest(GeminiGenerateContentRequest request, int startIndex = 0)
    {
        var sb = new StringBuilder();

        var allContents = request.Contents ?? [];
        var isDelta = startIndex > 0 && startIndex < allContents.Count;
        var contents = isDelta ? allContents.Skip(startIndex).ToList() : allContents;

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

        if (!isDelta)
        {
            var sysInstruction = request.SystemInstruction ?? request.SystemInstructionSnake;
            var sysText = ExtractPartsText(sysInstruction?.Parts);
            if (!string.IsNullOrWhiteSpace(sysText))
            {
                sb.AppendLine();
                sb.AppendLine("[System Instruction]");
                sb.AppendLine(sysText);
            }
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

    public static List<ImageAttachment> ExtractGeminiImages(GeminiGenerateContentRequest request, int startIndex = 0)
    {
        var images = new List<ImageAttachment>();
        if (request.Contents is null) return images;

        var start = startIndex > 0 && startIndex < request.Contents.Count ? startIndex : 0;
        for (var i = start; i < request.Contents.Count; i++)
        {
            var content = request.Contents[i];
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

    public string BuildFromOpenAiRequest(OpenAiChatCompletionRequest request, int startIndex = 0)
    {
        var sb = new StringBuilder();
        var hasActiveTools = request.Tools is { Count: > 0 } && !IsToolChoiceNone(request.ToolChoice);

        var messages = request.Messages ?? [];
        var allNonSystem = messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(m.Role, "developer", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var isDelta = startIndex > 0 && startIndex < allNonSystem.Count;
        var nonSystem = isDelta ? allNonSystem.Skip(startIndex).ToList() : allNonSystem;

        if (hasActiveTools)
        {
            AppendToolProtocolHeader(sb, request.Tools!, request.ToolChoice);
        }
        else if (!isDelta)
        {
            AppendSafetyHeader(sb);
        }

        if (!isDelta)
        {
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
        }

        if (nonSystem.Count == 1 && string.Equals(nonSystem[0].Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(nonSystem[0].GetTextContent());
        }
        else if (nonSystem.Count > 0)
        {
            sb.AppendLine("[Conversation]");
            foreach (var msg in nonSystem)
            {
                var role = msg.Role.Trim().ToLowerInvariant();
                if (role == "tool")
                {
                    var idText = string.IsNullOrWhiteSpace(msg.ToolCallId) ? "unknown" : msg.ToolCallId;
                    var nameText = string.IsNullOrWhiteSpace(msg.Name) ? "tool" : msg.Name;
                    sb.AppendLine($"ToolResult (id={idText}, name={nameText}): {msg.GetTextContent()}");
                }
                else if (role == "assistant" && msg.ToolCalls is { Count: > 0 })
                {
                    var text = msg.GetTextContent();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.AppendLine($"Assistant: {text}");
                    }
                    sb.AppendLine($"Assistant [tool_calls]: {JsonSerializer.Serialize(msg.ToolCalls)}");
                }
                else
                {
                    var label = role == "assistant" ? "Assistant" : "User";
                    var text = msg.GetTextContent();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.AppendLine($"{label}: {text}");
                    }
                }
            }
            sb.AppendLine();
            sb.Append("Respond as Assistant to the latest message.");
        }

        return sb.ToString().Trim();
    }

    private static bool IsToolChoiceNone(JsonElement? toolChoice) =>
        toolChoice is { ValueKind: JsonValueKind.String } elem &&
        string.Equals(elem.GetString(), "none", StringComparison.OrdinalIgnoreCase);

    private static void AppendToolProtocolHeader(StringBuilder sb, IReadOnlyList<OpenAiTool> tools, JsonElement? toolChoice)
    {
        sb.AppendLine("[External Client Tools Protocol]");
        sb.AppendLine("Do NOT use any internal CLI/local filesystem/shell tools of your own environment.");
        sb.AppendLine("Instead, the CALLING CLIENT provides the external tools listed below and will execute them for you.");
        sb.AppendLine("NEVER claim you do not have access to these tools.");
        sb.AppendLine("Whenever you need to call one or more tools, emit ONLY XML-wrapped JSON blocks in this exact format:");
        sb.AppendLine("<tool_call>{\"name\":\"tool_name\",\"arguments\":{\"param\":\"value\"}}</tool_call>");
        sb.AppendLine("You may emit multiple <tool_call>...</tool_call> blocks in one response.");
        sb.AppendLine("After receiving ToolResult messages, continue calling more tools if needed or provide your final natural-language answer without <tool_call> tags.");

        if (toolChoice is { ValueKind: JsonValueKind.String } choiceStr &&
            string.Equals(choiceStr.GetString(), "required", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("IMPORTANT: You MUST call at least one tool from the list below in your response.");
        }
        else if (toolChoice is { ValueKind: JsonValueKind.Object } choiceObj &&
                 choiceObj.TryGetProperty("function", out var fnProp) &&
                 fnProp.TryGetProperty("name", out var nameProp) &&
                 nameProp.ValueKind == JsonValueKind.String)
        {
            sb.AppendLine($"IMPORTANT: You MUST call the tool '{nameProp.GetString()}' in your response.");
        }

        sb.AppendLine();
        sb.AppendLine("[Available Client Tools]");
        foreach (var tool in tools)
        {
            var fn = tool.Function;
            if (fn is null || string.IsNullOrWhiteSpace(fn.Name)) continue;
            var paramsJson = fn.Parameters.HasValue ? fn.Parameters.Value.GetRawText() : "{}";
            sb.AppendLine($"- {fn.Name}: {fn.Description ?? string.Empty} | parameters: {paramsJson}");
        }
        sb.AppendLine();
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
