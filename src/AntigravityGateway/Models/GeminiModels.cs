using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntigravityGateway.Models;

public sealed class GeminiGenerateContentRequest
{
    [JsonPropertyName("contents")]
    [Description("Danh sách tin nhắn hội thoại (vai trò user / model).")]
    public List<GeminiContent>? Contents { get; set; }

    [JsonPropertyName("systemInstruction")]
    [Description("Hướng dẫn hệ thống (system prompt) định hình cách trả lời của AI.")]
    public GeminiContent? SystemInstruction { get; set; }

    [JsonPropertyName("system_instruction")]
    [Description("Alias dạng snake_case của systemInstruction.")]
    public GeminiContent? SystemInstructionSnake { get; set; }

    [JsonPropertyName("generationConfig")]
    [Description("Cấu hình sinh văn bản (temperature, định dạng JSON, schema...).")]
    public GeminiGenerationConfig? GenerationConfig { get; set; }
}

public sealed class GeminiContent
{
    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Description("Vai trò người gửi: 'user' hoặc 'model'.")]
    public string? Role { get; set; }

    [JsonPropertyName("parts")]
    [Description("Các phần nội dung (văn bản text hoặc ảnh base64 inlineData).")]
    public List<GeminiPart>? Parts { get; set; }
}

public sealed class GeminiPart
{
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Description("Nội dung văn bản.")]
    public string? Text { get; set; }

    [JsonPropertyName("thought")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Description("Đánh dấu phần suy luận nội bộ (nếu có).")]
    public bool? Thought { get; set; }

    [JsonPropertyName("inlineData")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Description("Ảnh đính kèm dạng base64 (chuẩn Google AI Studio).")]
    public GeminiInlineData? InlineData { get; set; }

    [JsonPropertyName("inline_data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Description("Alias dạng snake_case của inlineData.")]
    public GeminiInlineData? InlineDataSnake { get; set; }
}

public sealed class GeminiInlineData
{
    [JsonPropertyName("mimeType")]
    [Description("Định dạng MIME của ảnh (vd: 'image/png', 'image/jpeg', 'image/webp').")]
    public string? MimeType { get; set; }

    [JsonPropertyName("mime_type")]
    [Description("Alias dạng snake_case của mimeType.")]
    public string? MimeTypeSnake { get; set; }

    [JsonPropertyName("data")]
    [Description("Chuỗi dữ liệu ảnh đã mã hóa base64 (không gồm tiền tố data:...).")]
    public string? Data { get; set; }

    [JsonIgnore]
    public string ResolvedMimeType => MimeType ?? MimeTypeSnake ?? "image/png";
}

public sealed class GeminiGenerationConfig
{
    [JsonPropertyName("temperature")]
    [Description("Độ sáng tạo của câu trả lời (0.0 – 2.0).")]
    public double? Temperature { get; set; }

    [JsonPropertyName("topP")]
    [Description("Ngưỡng xác suất lấy mẫu nucleus (0.0 – 1.0).")]
    public double? TopP { get; set; }

    [JsonPropertyName("topK")]
    [Description("Số lượng token ứng viên tối đa ở mỗi bước.")]
    public int? TopK { get; set; }

    [JsonPropertyName("maxOutputTokens")]
    [Description("Số token tối đa trong câu trả lời.")]
    public int? MaxOutputTokens { get; set; }

    [JsonPropertyName("stopSequences")]
    [Description("Danh sách chuỗi ký tự để dừng sinh văn bản.")]
    public List<string>? StopSequences { get; set; }

    [JsonPropertyName("responseMimeType")]
    [Description("Định dạng đầu ra mong muốn (vd: 'application/json' để ép trả JSON).")]
    public string? ResponseMimeType { get; set; }

    [JsonPropertyName("responseSchema")]
    [Description("JSON Schema ép cấu trúc dữ liệu trả về.")]
    public JsonElement? ResponseSchema { get; set; }

    [JsonPropertyName("responseJsonSchema")]
    [Description("JSON Schema chuẩn, dùng thay cho responseSchema.")]
    public JsonElement? ResponseJsonSchema { get; set; }

    /// <summary>Schema of the answer, or null when the client set none.</summary>
    public string? GetSchema() =>
        ResponseSchema is { ValueKind: JsonValueKind.Object } schema ? schema.GetRawText()
        : ResponseJsonSchema is { ValueKind: JsonValueKind.Object } jsonSchema ? jsonSchema.GetRawText()
        : null;

    /// <summary>True when the client expects the answer to be JSON.</summary>
    public bool WantsJson() =>
        string.Equals(ResponseMimeType, "application/json", StringComparison.OrdinalIgnoreCase) || GetSchema() is not null;
}

public sealed class GeminiGenerateContentResponse
{
    [JsonPropertyName("candidates")]
    public List<GeminiCandidate> Candidates { get; set; } = [];

    [JsonPropertyName("usageMetadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeminiUsageMetadata? UsageMetadata { get; set; }

    [JsonPropertyName("modelVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelVersion { get; set; }
}

public sealed class GeminiCandidate
{
    [JsonPropertyName("content")]
    public GeminiContent Content { get; set; } = new();

    [JsonPropertyName("finishReason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinishReason { get; set; }

    [JsonPropertyName("index")]
    public int Index { get; set; }
}

public sealed class GeminiUsageMetadata
{
    [JsonPropertyName("promptTokenCount")]
    public int PromptTokenCount { get; set; }

    [JsonPropertyName("candidatesTokenCount")]
    public int CandidatesTokenCount { get; set; }

    [JsonPropertyName("totalTokenCount")]
    public int TotalTokenCount { get; set; }

    [JsonPropertyName("thoughtsTokenCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ThoughtsTokenCount { get; set; }

    [JsonPropertyName("cachedContentTokenCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CachedContentTokenCount { get; set; }
}

public sealed class GeminiModelListResponse
{
    [JsonPropertyName("models")]
    public List<GeminiModelInfo> Models { get; set; } = [];
}

public sealed class GeminiModelInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("baseModelId")]
    public string BaseModelId { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "001";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("inputTokenLimit")]
    public int InputTokenLimit { get; set; } = 1_048_576;

    [JsonPropertyName("outputTokenLimit")]
    public int OutputTokenLimit { get; set; } = 65_536;

    [JsonPropertyName("supportedGenerationMethods")]
    public List<string> SupportedGenerationMethods { get; set; } =
    [
        "generateContent",
        "streamGenerateContent",
        "countTokens"
    ];
}

public sealed class GeminiCountTokensRequest
{
    [JsonPropertyName("contents")]
    public List<GeminiContent>? Contents { get; set; }

    [JsonPropertyName("generateContentRequest")]
    public GeminiGenerateContentRequest? GenerateContentRequest { get; set; }
}

public sealed record GeminiCountTokensResponse(
    [property: JsonPropertyName("totalTokens")] int TotalTokens);

public sealed record GeminiErrorResponse(
    [property: JsonPropertyName("error")] GeminiErrorDetail Error);

public sealed record GeminiErrorDetail(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("status")] string Status);
