using System.Text.Json;
using AntigravityGateway.Endpoints;
using AntigravityGateway.Middleware;
using AntigravityGateway.Models;
using AntigravityGateway.Options;
using AntigravityGateway.Services;
using Microsoft.Extensions.FileProviders;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AgyProxyOptions>(
    builder.Configuration.GetSection(AgyProxyOptions.SectionName));

builder.Services.AddHttpClient(HttpWorkerTransport.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
});

builder.Services.AddSingleton<WorkerPoolManager>();
builder.Services.AddSingleton<ConversationHistoryStore>();
builder.Services.AddSingleton<ConversationMatchStore>();
builder.Services.AddSingleton<LocalWorkerTransport>();
builder.Services.AddSingleton<IWorkerTransport, HttpWorkerTransport>();
builder.Services.AddSingleton<IAgyCliRunner, AgyCliRunner>();
builder.Services.AddSingleton<PromptBuilder>();
builder.Services.AddSingleton<SessionStore>();

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new OpenApiInfo
        {
            Title = "AntigravityGateway",
            Version = "v1",
            Description = """
                Local HTTP/SSE proxy for **Antigravity CLI (`agy`)** — chat-only mode.

                - **AI Chat & Docs Assistant**: [Open `/chat`](/chat) *(hỏi trực tiếp AI cách dùng API & test streaming)*
                - **Gemini API**: `/v1beta/models` (aliases `/v1/models` supported)
                - **OpenAI API**: `/v1/chat/completions` (alias `/v1beta/openai/chat/completions`)
                - **Auth**: Optional via `x-goog-api-key`, `?key=`, or `Authorization: Bearer` (disabled when `ApiKeys` is empty)
                """
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();

        document.Components.SecuritySchemes["GoogleApiKeyHeader"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = "x-goog-api-key"
        };

        document.Components.SecuritySchemes["GoogleApiKeyQuery"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Query,
            Name = "key"
        };

        document.Components.SecuritySchemes["BearerAuth"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer"
        };

        return Task.CompletedTask;
    });
});

var proxyOptions = builder.Configuration
    .GetSection(AgyProxyOptions.SectionName)
    .Get<AgyProxyOptions>() ?? new AgyProxyOptions();

builder.Services.AddCors(cors =>
{
    cors.AddDefaultPolicy(policy =>
    {
        if (proxyOptions.AllowedOrigins.Contains("*"))
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
        else
        {
            policy.WithOrigins(proxyOptions.AllowedOrigins.ToArray())
                  .AllowAnyHeader()
                  .AllowAnyMethod();
        }
    });
});

var app = builder.Build();

app.UseCors();

app.UseExceptionHandler(errApp =>
{
    errApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json; charset=utf-8";
        var error = new GeminiErrorResponse(
            new GeminiErrorDetail(500, "Internal proxy error.", "INTERNAL"));
        await context.Response.WriteAsync(
            JsonSerializer.Serialize(error, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    });
});

app.UseMiddleware<ApiKeyAuthMiddleware>();
app.UseStaticFiles();

var generatedImagesDir = OpenAiEndpoints.GetGeneratedImagesDirectory();
Directory.CreateDirectory(generatedImagesDir);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(generatedImagesDir),
    RequestPath = "/_generated"
});

// OpenAPI JSON spec & Scalar interactive documentation UI
app.MapOpenApi();
app.MapScalarApiReference(options =>
{
    options.Title = "AntigravityGateway";
    options.Theme = ScalarTheme.DeepSpace;
    options.DefaultHttpClient = new(ScalarTarget.JavaScript, ScalarClient.Fetch);
    options.HideModels = true;
    options.DisableAgent();
    options.HeadContent = "<script src=\"/scalar-ai-widget.js\" defer></script>";
});

app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
app.MapGet("/chat", (IWebHostEnvironment env) =>
{
    var filePath = Path.Combine(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"), "chat.html");
    return Results.File(filePath, "text/html; charset=utf-8");
}).ExcludeFromDescription();

app.MapHealthEndpoints();
app.MapGeminiEndpoints();
app.MapOpenAiEndpoints();
app.MapSessionEndpoints();

app.Run();

public partial class Program;
