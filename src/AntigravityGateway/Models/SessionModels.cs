using System.ComponentModel;
using System.Text.Json.Serialization;

namespace AntigravityGateway.Models;

public sealed record CreateSessionRequest(
    [property: JsonPropertyName("model")]
    [property: Description("Tên model của agy dùng cho phiên này (vd: 'gemini-4-hydrogen-medium').")]
    string? Model = null,

    [property: JsonPropertyName("title")]
    [property: Description("Tên gợi nhớ cho phiên hội thoại (tùy chọn).")]
    string? Title = null,

    [property: JsonPropertyName("systemInstruction")]
    [property: Description("Hướng dẫn hệ thống cố định cho toàn bộ phiên (tùy chọn).")]
    string? SystemInstruction = null);

public sealed record SessionChatRequest(
    [property: JsonPropertyName("message")]
    [property: Description("Nội dung tin nhắn gửi tới AI (bắt buộc).")]
    string Message,

    [property: JsonPropertyName("model")]
    [property: Description("Tên model của agy (tùy chọn, mặc định dùng model của phiên hoặc DefaultModel).")]
    string? Model = null,

    [property: JsonPropertyName("systemInstruction")]
    [property: Description("Hướng dẫn hệ thống bổ sung cho lượt chat mới (tùy chọn).")]
    string? SystemInstruction = null,

    [property: JsonPropertyName("conversationId")]
    [property: Description("ID hội thoại của agy CLI để tiếp tục giữ ngữ cảnh cũ (tùy chọn).")]
    string? ConversationId = null,

    [property: JsonPropertyName("images")]
    [property: Description("Danh sách ảnh đính kèm dạng base64 (tùy chọn).")]
    List<GeminiInlineData>? Images = null,

    [property: JsonPropertyName("stream")]
    [property: Description("true: trả về luồng SSE (event: init/delta/done); false: trả về JSON.")]
    bool Stream = false);

public sealed record SessionChatResponse(
    [property: JsonPropertyName("response")]
    [property: Description("Nội dung câu trả lời từ AI.")]
    string Response,

    [property: JsonPropertyName("model")]
    [property: Description("Model đã xử lý yêu cầu.")]
    string Model,

    [property: JsonPropertyName("sessionId")]
    [property: Description("ID phiên trên proxy (nếu gọi qua /api/sessions).")]
    string? SessionId,

    [property: JsonPropertyName("conversationId")]
    [property: Description("ID hội thoại thực tế của agy CLI.")]
    string? ConversationId,

    [property: JsonPropertyName("usage")]
    [property: Description("Thống kê số lượng token đã sử dụng.")]
    AgyTokenUsage? Usage);
