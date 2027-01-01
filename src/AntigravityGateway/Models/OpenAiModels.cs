using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntigravityGateway.Models;

public sealed class OpenAiChatCompletionRequest
{
    [JsonPropertyName("model")]
    [Description("Tên model của agy (vd: 'gemini-4-hydrogen-medium'). Để trống sẽ dùng DefaultModel.")]
    public string? Model { get; set; }

    [JsonPropertyName("messages")]
    [Description("Danh sách tin nhắn theo thứ tự thời gian (system / user / assistant).")]
    public List<OpenAiMessage>? Messages { get; set; }

    [JsonPropertyName("stream")]
    [Description("true: trả về luồng SSE từng đoạn; false: trả về 1 cục JSON đầy đủ.")]
    public bool Stream { get; set; }

    [JsonPropertyName("temperature")]
    [Description("Độ sáng tạo của câu trả lời (tùy chọn).")]
    public double? Temperature { get; set; }

    [JsonPropertyName("max_tokens")]
    [Description("Số token tối đa của câu trả lời (tùy chọn).")]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("user")]
    [Description("Mã định danh người dùng cuối để theo dõi (tùy chọn).")]
    public string? User { get; set; }

    [JsonPropertyName("tools")]
    [Description("Danh sách công cụ (function calling) theo chuẩn OpenAI.")]
    public List<OpenAiTool>? Tools { get; set; }

    [JsonPropertyName("tool_choice")]
    [Description("Chiến lược chọn tool: 'auto', 'none', 'required' hoặc object chỉ định tên function.")]
    public JsonElement? ToolChoice { get; set; }

    [JsonPropertyName("response_format")]
    [Description("Định dạng đầu ra: 'json_object' hoặc 'json_schema' trả về JSON thuần, không kèm lời dẫn.")]
    public JsonElement? ResponseFormat { get; set; }

    [JsonPropertyName("store")]
    [Description("false: yêu cầu dùng một lần, luôn mở hội thoại agy mới và xóa hội thoại đó sau khi xong.")]
    public bool? Store { get; set; }

    /// <summary>True when the client expects the answer to be JSON.</summary>
    public bool WantsJson() =>
        ResponseFormat is { ValueKind: JsonValueKind.Object } format &&
        format.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() is "json_object" or "json_schema";

    /// <summary>Raw JSON schema of <c>response_format: { type: "json_schema", json_schema: { schema } }</c>, if any.</summary>
    public string? GetResponseJsonSchema() =>
        ResponseFormat is { ValueKind: JsonValueKind.Object } format &&
        format.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() == "json_schema" &&
        format.TryGetProperty("json_schema", out var wrapper) &&
        wrapper.ValueKind == JsonValueKind.Object &&
        wrapper.TryGetProperty("schema", out var schema) &&
        schema.ValueKind == JsonValueKind.Object
            ? schema.GetRawText()
            : null;
}

public sealed class OpenAiMessage
{
    [JsonPropertyName("role")]
    [Description("Vai trò: 'system', 'user', 'assistant', hoặc 'tool'.")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    [Description("Chuỗi văn bản, hoặc mảng [{ type: 'text', text }, { type: 'image_url', image_url: { url: 'data:image/png;base64,...' } }].")]
    public JsonElement Content { get; set; }

    [JsonPropertyName("tool_calls")]
    public List<OpenAiToolCall>? ToolCalls { get; set; }

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    public string GetTextContent()
    {
        if (Content.ValueKind == JsonValueKind.String)
        {
            return Content.GetString() ?? string.Empty;
        }

        if (Content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in Content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    var text = textProp.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        parts.Add(text);
                    }
                }
            }

            return string.Join("\n", parts);
        }

        return string.Empty;
    }

    public List<ImageAttachment> ExtractImages()
    {
        var images = new List<ImageAttachment>();
        if (Content.ValueKind != JsonValueKind.Array) return images;

        foreach (var item in Content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("type", out var typeProp) ||
                !string.Equals(typeProp.GetString(), "image_url", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? url = null;
            if (item.TryGetProperty("image_url", out var imgProp))
            {
                if (imgProp.ValueKind == JsonValueKind.String)
                {
                    url = imgProp.GetString();
                }
                else if (imgProp.ValueKind == JsonValueKind.Object &&
                         imgProp.TryGetProperty("url", out var urlProp) &&
                         urlProp.ValueKind == JsonValueKind.String)
                {
                    url = urlProp.GetString();
                }
            }

            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var semiIdx = url.IndexOf(';');
            var commaIdx = url.IndexOf(',');
            if (commaIdx <= 0) continue;

            var mime = semiIdx > 5 && semiIdx < commaIdx
                ? url[5..semiIdx]
                : "image/png";
            var data = url[(commaIdx + 1)..].Trim();
            if (!string.IsNullOrEmpty(data))
            {
                images.Add(new ImageAttachment(mime, data));
            }
        }

        return images;
    }
}

public sealed record OpenAiChatCompletionResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("choices")] List<OpenAiChoice> Choices,
    [property: JsonPropertyName("usage")] OpenAiUsage Usage);

public sealed record OpenAiChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("message")] OpenAiResponseMessage Message,
    [property: JsonPropertyName("finish_reason")] string FinishReason);

public sealed record OpenAiResponseMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("tool_calls")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<OpenAiToolCall>? ToolCalls = null);

public sealed record OpenAiTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenAiToolFunction Function);

public sealed record OpenAiToolFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Description = null,
    [property: JsonPropertyName("parameters")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Parameters = null);

public sealed record OpenAiToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenAiToolCallFunction Function,
    [property: JsonPropertyName("index")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Index = null);

public sealed record OpenAiToolCallFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

public sealed record OpenAiPromptTokensDetails(
    [property: JsonPropertyName("cached_tokens")] int CachedTokens);

public sealed record OpenAiUsage(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens_details")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    OpenAiPromptTokensDetails? PromptTokensDetails = null);

public sealed record OpenAiChatCompletionChunk(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("choices")] List<OpenAiChunkChoice> Choices);

public sealed record OpenAiChunkChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("delta")] OpenAiDelta Delta,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

public sealed record OpenAiDelta(
    [property: JsonPropertyName("role")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Role = null,
    [property: JsonPropertyName("content")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Content = null,
    [property: JsonPropertyName("tool_calls")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<OpenAiToolCall>? ToolCalls = null);

public sealed record OpenAiModelListResponse(
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("data")] List<OpenAiModelItem> Data);

public sealed record OpenAiModelItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("owned_by")] string OwnedBy);

public sealed class OpenAiImageGenerationRequest
{
    [JsonPropertyName("prompt")]
    [Description("Mô tả chi tiết hình ảnh cần tạo (bắt buộc).")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("model")]
    [Description("Model agy điều phối tạo ảnh (tùy chọn, mặc định dùng DefaultModel).")]
    public string? Model { get; set; }

    [JsonPropertyName("n")]
    [Description("Số lượng ảnh cần tạo (1–4, mặc định 1).")]
    public int? N { get; set; }

    [JsonPropertyName("size")]
    [Description("Kích thước hoặc tỷ lệ ảnh (vd: '1024x1024', '16:9', '9:16').")]
    public string? Size { get; set; }

    [JsonPropertyName("quality")]
    [Description("Chất lượng ảnh (vd: 'standard', 'hd').")]
    public string? Quality { get; set; }

    [JsonPropertyName("response_format")]
    [Description("Định dạng trả về: 'b64_json' (mặc định) hoặc 'url'.")]
    public string? ResponseFormat { get; set; }

    [JsonPropertyName("images")]
    [Description("Danh sách ảnh gốc (base64) để chỉnh sửa image-to-image (tùy chọn).")]
    public List<GeminiInlineData>? Images { get; set; }

    [JsonPropertyName("source_image_url")]
    [Description("URL ảnh nội bộ /_generated/... từ lượt tạo trước để sửa nối tiếp (tùy chọn).")]
    public string? SourceImageUrl { get; set; }
}

public sealed record OpenAiImageGenerationResponse(
    [property: JsonPropertyName("created")]
    [property: Description("Unix timestamp thời điểm tạo ảnh.")]
    long Created,

    [property: JsonPropertyName("data")]
    [property: Description("Danh sách ảnh đã tạo.")]
    List<OpenAiImageData> Data);

public sealed record OpenAiImageData(
    [property: JsonPropertyName("b64_json")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Description("Dữ liệu ảnh mã hóa base64 (khi response_format = 'b64_json').")]
    string? B64Json = null,

    [property: JsonPropertyName("url")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Description("URL tải ảnh trực tiếp (khi response_format = 'url').")]
    string? Url = null,

    [property: JsonPropertyName("revised_prompt")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Description("Prompt đã dùng để sinh ảnh.")]
    string? RevisedPrompt = null);
