using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenAI;
using OpenAI.Responses;
using Scalar.AspNetCore;
using System.ClientModel;
using System.IO.Compression;
using System.Threading.RateLimiting;
using Verdure.Mcp.Infrastructure.Data;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Authentication;
using Verdure.Mcp.Server.Endpoints;
using Verdure.Mcp.Server.Extensions;
using Verdure.Mcp.Server.Hubs;
using Verdure.Mcp.Server.Services;
using Verdure.Mcp.Server.Settings;
using Verdure.Mcp.Server.Tools;
using Verdure.Mcp.Server.Utils;

var builder = WebApplication.CreateBuilder(args);

// 本地私密配置（含 API Key），已在 .gitignore 中忽略，不存在时自动跳过
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Add configuration
builder.Services.Configure<AzureOpenAISettings>(
    builder.Configuration.GetSection(AzureOpenAISettings.SectionName));
builder.Services.Configure<EmailSettings>(
    builder.Configuration.GetSection(EmailSettings.SectionName));
builder.Services.Configure<AuthenticationSettings>(
    builder.Configuration.GetSection(AuthenticationSettings.SectionName));
builder.Services.Configure<KeycloakSettings>(
    builder.Configuration.GetSection(KeycloakSettings.SectionName));
builder.Services.Configure<TokenValidationSettings>(
    builder.Configuration.GetSection(TokenValidationSettings.SectionName));
builder.Services.Configure<ImageStorageSettings>(
    builder.Configuration.GetSection(ImageStorageSettings.SectionName));
builder.Services.Configure<AudioStorageSettings>(
    builder.Configuration.GetSection(AudioStorageSettings.SectionName));
builder.Services.Configure<AzureSpeechSettings>(
    builder.Configuration.GetSection(AzureSpeechSettings.SectionName));

// Add database context
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<McpDbContext>(options =>
    options.UseNpgsql(connectionString,
        b => b.MigrationsAssembly("Verdure.Mcp.Server")));

// Add Hangfire services
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(options =>
        options.UseNpgsqlConnection(connectionString)));

builder.Services.AddHangfireServer();

// Add HTTP context accessor
builder.Services.AddHttpContextAccessor();

// Add memory cache for workflow caching
builder.Services.AddMemoryCache(options =>
{
    options.SizeLimit = 100;  // Max 100 workflows in cache
});

// Add infrastructure services
// 生图服务：默认走阿里云百炼（通义万相），可通过 ImageGeneration:Provider=Azure 切回 Azure OpenAI
builder.Services.Configure<ImageGenerationSettings>(
    builder.Configuration.GetSection(ImageGenerationSettings.SectionName));
builder.Services.AddHttpClient();

var imageGenerationProvider = builder.Configuration[$"{ImageGenerationSettings.SectionName}:Provider"] ?? "Alibaba";
if (string.Equals(imageGenerationProvider, "Azure", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IImageGenerationService, ImageGenerationService>();
}
else
{
    builder.Services.AddScoped<IImageGenerationService, AlibabaImageGenerationService>();
}
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<ITokenValidationService, TokenValidationService>();
builder.Services.AddScoped<IMcpServiceService, McpServiceService>();
builder.Services.AddScoped<IImageStorageService, ImageStorageService>();
builder.Services.AddScoped<IAudioStorageService, AudioStorageService>();
builder.Services.AddScoped<IAudioSynthesisService, AudioSynthesisService>();

// 语音合成（TTS）：提供方可切换（DeepSeek / AzureSpeech / None），输出格式由 Tts:OutputFormat 决定
builder.Services.Configure<TtsSettings>(builder.Configuration.GetSection(TtsSettings.SectionName));
builder.Services.Configure<AudioStorageSettings>(builder.Configuration.GetSection(AudioStorageSettings.SectionName));

var ttsProvider = builder.Configuration[$"{TtsSettings.SectionName}:Provider"] ?? "DeepSeek";
if (ttsProvider.Equals("None", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<ITtsProvider, DisabledTtsProvider>();
}
else if (ttsProvider.Equals("AzureSpeech", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<ITtsProvider, AzureSpeechTtsProvider>();
}
else
{
    builder.Services.AddScoped<ITtsProvider, DeepSeekTtsProvider>();
}

builder.Services.AddSingleton<IAudioTranscoder, FfmpegAudioTranscoder>();
builder.Services.AddScoped<ITtsService, TtsService>();
builder.Services.AddScoped<IAudioStorageService, AudioStorageService>();

// Add AI Group Chat services
// 对话模型由 IChatClient 提供：优先 DeepSeek（Responses API，OpenAI 兼容），
// 未配置 DeepSeek 时回退到 AzureOpenAIChat（WorkflowManager 的 Agent Framework 依赖它）
builder.Services.Configure<AiChatSettings>(
    builder.Configuration.GetSection(AiChatSettings.SectionName));
builder.Services.Configure<AzureOpenAIChatSettings>(
    builder.Configuration.GetSection(AzureOpenAIChatSettings.SectionName));

var aiChatSettings = builder.Configuration.GetSection(AiChatSettings.SectionName).Get<AiChatSettings>();
var useDeepSeek = aiChatSettings is not null &&
                  aiChatSettings.Provider.Equals("DeepSeek", StringComparison.OrdinalIgnoreCase) &&
                  !string.IsNullOrWhiteSpace(aiChatSettings.DeepSeek.ApiKey);
var azureChatSettings = builder.Configuration.GetSection(AzureOpenAIChatSettings.SectionName).Get<AzureOpenAIChatSettings>();
var useAzureChat = azureChatSettings is not null &&
                   !string.IsNullOrWhiteSpace(azureChatSettings.Endpoint) &&
                   !azureChatSettings.Endpoint.Contains("your-resource", StringComparison.OrdinalIgnoreCase);

if (useDeepSeek)
{
    // DeepSeek 官方 Responses API：POST {Endpoint}/responses
    builder.Services.AddSingleton<IChatClient>(_ =>
    {
        var options = new ResponsesClientOptions
        {
            Endpoint = new Uri(aiChatSettings!.DeepSeek.Endpoint)
        };
        var responsesClient = new ResponsesClient(new ApiKeyCredential(aiChatSettings.DeepSeek.ApiKey), options);
        return responsesClient.AsIChatClient(aiChatSettings.DeepSeek.Model);
    });
}
else if (useAzureChat)
{
    builder.Services.AddSingleton<IChatClient>(sp =>
    {
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("IChatClient");
        logger.LogInformation(
            "Configuring IChatClient with Azure OpenAI: {Endpoint}, deployment: {Deployment}",
            azureChatSettings!.Endpoint, azureChatSettings.DeploymentName);

        var azureClient = new Azure.AI.OpenAI.AzureOpenAIClient(
            new Uri(azureChatSettings.Endpoint),
            new Azure.AzureKeyCredential(azureChatSettings.ApiKey));

        return azureClient.GetChatClient(azureChatSettings.DeploymentName).AsIChatClient();
    });
}
else
{
    // WorkflowManager 强依赖 IChatClient；两者都没配时给出明确错误而不是启动后神秘失败
    throw new InvalidOperationException(
        "AI 对话模型未配置：请在 appsettings.json 中配置 AiChat:DeepSeek:ApiKey（推荐）或 AzureOpenAIChat:Endpoint/ApiKey");
}

builder.Services.AddScoped<IAgentOrchestrationService, AgentOrchestrationService>();
builder.Services.AddScoped<ChatRoomSeeder>();

// Add WorkflowManager as singleton (for workflow caching)
builder.Services.AddSingleton<WorkflowManager>();

// Add HttpClientFactory for MCP Tool Service
// ⭐ 配置 MCP 工具调用超时
builder.Services.AddHttpClient("McpClient", client =>
{
    client.DefaultRequestHeaders.Add("User-Agent", "Verdure-MCP-Server/1.0");
    client.Timeout = TimeSpan.FromSeconds(100); // MCP 工具调用全局超时 100 秒
});
builder.Services.AddHttpClient(); // 保留默认 HttpClient 注册

// Add MCP Tool Service for agents (provides tools as AIFunctions)
// This will dynamically load tools from configured MCP servers
builder.Services.AddSingleton<McpToolService>();

// Add SignalR for device hub
builder.Services.AddSignalR();

// Add device push service
builder.Services.AddScoped<IDevicePushService, DevicePushServiceImpl>();

// Add MCP tool filter service
builder.Services.AddSingleton<McpToolFilterService>();

// Add background job
builder.Services.AddScoped<ImageGenerationBackgroundJob>();
// Background job for delayed music/audio pushes
builder.Services.AddScoped<MusicPushBackgroundJob>();
// Background job for AI group chat messages
builder.Services.AddScoped<ChatMessageBackgroundJob>();

// Add MCP Server with HTTP transport and route-based tool filtering
builder.Services.AddMcpServer()
    .WithHttpTransport(options =>
    {
        // MCP C# SDK 2.x 把 Streamable HTTP 的默认会话模式改成 Stateless（2026-07-28 协议修订取消了 Mcp-Session-Id）。
        // 显式保持原有行为：走 initialize 握手的客户端依旧拿到真正的会话（Mcp-Session-Id + GET/DELETE），
        // 使用新协议修订的客户端则在同一端点上走无状态，避免升级后现有客户端行为发生变化。
        options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;

        // Configure per-session options to filter tools based on route
        options.ConfigureSessionOptions = async (httpContext, mcpOptions, cancellationToken) =>
        {
            // Get the tool filter service
            var filterService = httpContext.RequestServices.GetRequiredService<McpToolFilterService>();

            // Get the tool category from route parameter
            var toolCategory = httpContext.Request.RouteValues["toolCategory"]?.ToString() ?? "all";

            // Get all registered tools
            var allTools = mcpOptions.ToolCollection?.ToList() ?? new List<ModelContextProtocol.Server.McpServerTool>();

            // Filter tools using the service
            var filteredTools = filterService.FilterTools(allTools, toolCategory);

            // Apply filtered tools to the session
            filterService.ApplyFilteredTools(mcpOptions, filteredTools);

            await Task.CompletedTask;
        };
    })
    .WithToolsFromAssembly();

// Add OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddOpenApi();

// Configure Keycloak JWT authentication
var keycloakSettings = builder.Configuration.GetSection(KeycloakSettings.SectionName).Get<KeycloakSettings>();
if (keycloakSettings != null && !string.IsNullOrEmpty(keycloakSettings.Authority))
{
    builder.Services.AddAuthentication(options =>
        {
            // Use policy selector as the default authenticate scheme so each request
            // will execute the selector to choose JwtBearer or ApiToken.
            options.DefaultAuthenticateScheme = "McpSelector";
            options.DefaultScheme = "McpSelector";
            // Keep JwtBearer as the default challenge so WWW-Authenticate remains Bearer when needed
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
    {
        options.Authority = keycloakSettings.RealmAuthority;
        options.Audience = keycloakSettings.Audience ?? keycloakSettings.ClientId;
        options.RequireHttpsMetadata = keycloakSettings.RequireHttpsMetadata;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var logger = context.HttpContext.RequestServices
                    .GetRequiredService<ILogger<Program>>();
                return AuthenticationExtensions.MapKeycloakRolesToStandardRoles(
                    context,
                    clientId: keycloakSettings.ClientId,
                    logger: logger);
            }
        };
    })
    // API token scheme (custom handler)
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>("ApiToken", options => { })
    // Policy scheme: choose which underlying scheme to use based on request path
    .AddPolicyScheme("McpSelector", "MCP selector", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            // 归一化路径：去掉尾部斜杠，兼容 /mcp、/mcp/、/{category}/mcp、/{category}/mcp/
            // 以及 MCP 传输可能扩展的子路径（如 /mcp/sse、/mcp/message）
            var path = (context.Request.Path.Value ?? string.Empty).TrimEnd('/');
            if (path.Equals("/mcp", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/mcp/", StringComparison.OrdinalIgnoreCase))
            {
                return "ApiToken";
            }
            // Otherwise use JWT Bearer for admin/API endpoints
            return JwtBearerDefaults.AuthenticationScheme;
        };
    });

    // Configure authorization with case-insensitive role policy
    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("AdminPolicy", policy =>
            policy.RequireAssertion(context =>
                context.User.IsInRole("admin") ||
                context.User.IsInRole("Admin") ||
                context.User.Claims.Any(c =>
                    c.Type == System.Security.Claims.ClaimTypes.Role &&
                    c.Value.Equals("admin", StringComparison.OrdinalIgnoreCase))));
    });
}

// Add OpenTelemetry
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("*")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation())
    .WithMetrics(metrics => metrics
        .AddMeter("*")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation())
    .WithLogging();

// 响应压缩：Blazor WASM 首屏依赖的静态资源由 UseStaticFiles 直接提供，
// 此前是未压缩传输（MudBlazor.min.css 610KB、AuthenticationService.js 292KB、MudBlazor.min.js 75KB）。
// _framework 下的 .br/.gz 预压缩资源会带 Content-Encoding 头，压缩中间件会自动跳过，不会重复压缩。
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    // 补充默认未覆盖的类型：application/wasm 用于 _framework 兜底，image/svg+xml 用于 MudBlazor 图标
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
    [
        "application/wasm",
        "image/svg+xml"
    ]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);

// MCP 调用频率限制：每个 token/用户每分钟最多 N 次请求。
// 每次工具调用都可能触发按量计费的外部 API（大模型、生图、TTS），
// 没有限流时客户端重试/循环会无限放大成本。
var mcpRateLimitPermits = builder.Configuration.GetValue("RateLimit:McpPermitPerMinute", 60);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!IsMcpRequest(context.Request))
        {
            return RateLimitPartition.GetNoLimiter("non-mcp");
        }

        var partitionKey = ResolveRateLimitKey(context);
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = mcpRateLimitPermits,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    });
});

var app = builder.Build();

// Log version information at startup
var logger = app.Services.GetRequiredService<ILogger<Program>>();
if (VersionHelpers.ApiDisplayVersion is string version)
{
    logger.LogInformation("Verdure MCP Server version: {Version}", version);
    if (VersionHelpers.RuntimeVersion is string runtimeVersion)
    {
        logger.LogInformation(".NET Runtime version: {RuntimeVersion}", runtimeVersion);
    }
}

// Apply database migrations
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<McpDbContext>();

    try
    {
        await dbContext.Database.MigrateAsync();
        app.Logger.LogInformation("Database migrations applied successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Could not apply migrations. Database may not be available or migrations may not exist yet.");
    }

    // Seed AI group chat data in development environment
    if (app.Environment.IsDevelopment())
    {
        try
        {
            var seeder = scope.ServiceProvider.GetRequiredService<ChatRoomSeeder>();
            await seeder.SeedAsync();
            app.Logger.LogInformation("AI group chat seed data initialized");
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Could not seed AI group chat data");
        }
    }

    // ✅ No longer need to initialize MCP Tool Service at startup
    // Tools will be loaded lazily when needed (GetToolsForCapabilitiesAsync)
}

// Configure the HTTP request pipeline
// 压缩中间件必须在任何写入响应体的中间件之前注册
app.UseResponseCompression();

// 限流放在静态资源之后、鉴权之前：MCP 分区按令牌/用户/IP 计算，不依赖认证结果
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    app.UseWebAssemblyDebugging();
}

// Serve Blazor WASM static files
app.UseBlazorFrameworkFiles();
// 首屏体积优化：wwwroot 下的静态资源统一响应压缩（见 AddResponseCompression），
// 这里再补上缓存策略——除 appsettings.json（运行时可能被挂载替换）外，其余资源允许缓存一天，
// 省掉重复访问时的条件请求往返；ETag/Last-Modified 仍由静态文件中间件负责，资源更新后浏览器会立即拿到新版本。
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = ctx.File.Name.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase)
            ? "no-cache"
            : "public,max-age=86400";
    }
});

// Ensure generated-images directory exists and serve it
var imageStorageSettings = builder.Configuration.GetSection(ImageStorageSettings.SectionName).Get<ImageStorageSettings>();
if (imageStorageSettings != null)
{
    var imagePath = Path.Combine(app.Environment.WebRootPath ?? app.Environment.ContentRootPath, imageStorageSettings.StoragePath);
    if (!Directory.Exists(imagePath))
    {
        Directory.CreateDirectory(imagePath);
        app.Logger.LogInformation("创建图片存储目录: {ImagePath}", imagePath);
    }
}

// Use authentication and authorization
// Note: The order matters:
// 1. Keycloak JWT authentication (for /api/* endpoints)
// 2. Authorization policies
// 3. Bearer token authentication (for MCP endpoints only, excludes /api/*)
app.UseAuthentication();
app.UseAuthorization();

// Map MCP endpoints with route parameter for tool filtering
// All endpoints end with /mcp to clearly identify them as Streamable HTTP endpoints
// Supported routes:
// - /image/mcp : Only image generation tools
// - /email/mcp : Only email tools
// - /debug/mcp : Only debug tools (for troubleshooting)
// - /all/mcp   : All tools
var requireApiToken = builder.Configuration.GetValue($"{AuthenticationSettings.SectionName}:RequireToken", true);
var mcpCategoryEndpoint = app.MapMcp("/{toolCategory}/mcp");
var mcpRootEndpoint = app.MapMcp("/mcp").RequireHost("*");
if (requireApiToken)
{
    mcpCategoryEndpoint.RequireAuthorization();
    mcpRootEndpoint.RequireAuthorization();
}

if (app.Environment.IsDevelopment())
{
    app.MapHangfireDashboard("/hangfire");
}

// Health check endpoint
app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    timestamp = DateTime.UtcNow,
    version = "1.0.0"
}))
.WithName("HealthCheck")
.WithTags("Health")
.AllowAnonymous();

// Map API endpoints
app.MapApiEndpoints();

// Map version endpoint
app.MapVersionEndpoint();

// Map SignalR Device Hub
app.MapHub<DeviceHub>("/hub/device");

// Token management endpoints (for admin purposes - only available in development)
if (app.Environment.IsDevelopment())
{
    app.MapPost("/admin/tokens", async (
        string name,
        DateTime? expiresAt,
        ITokenValidationService tokenService,
        CancellationToken cancellationToken) =>
    {
        var token = await tokenService.CreateTokenAsync(name, expiresAt, cancellationToken);
        return Results.Ok(new { token, name, expiresAt, message = "Store this token securely. It will not be shown again." });
    })
    .WithName("CreateToken")
    .WithTags("Admin");

    // Device testing endpoints
    app.MapPost("/admin/device/send-message", async (
        SendMessageRequest request,
        IHubContext<DeviceHub> hubContext) =>
    {
        var userGroup = $"Users:{request.UserId}";
        var messageJson = System.Text.Json.JsonSerializer.Serialize(request.Message);
        await hubContext.Clients.Group(userGroup).SendAsync("CustomMessage", messageJson);
        return Results.Ok(new { success = true, sentTo = userGroup, message = request.Message });
    })
    .WithName("SendMessageToUser")
    .WithTags("Admin");

    app.MapPost("/admin/device/send-to-connection", async (
        SendToConnectionRequest request,
        IHubContext<DeviceHub> hubContext) =>
    {
        var messageJson = System.Text.Json.JsonSerializer.Serialize(request.Message);
        await hubContext.Clients.Client(request.ConnectionId).SendAsync("CustomMessage", messageJson);
        return Results.Ok(new { success = true, connectionId = request.ConnectionId, message = request.Message });
    })
    .WithName("SendMessageToConnection")
    .WithTags("Admin");

    app.MapGet("/admin/device/connections", async (McpDbContext dbContext) =>
    {
        var connections = await dbContext.DeviceConnections
            .Include(c => c.Device)
            .Select(c => new
            {
                c.ConnectionId,
                c.UserId,
                c.ConnectedAt,
                c.LastHeartbeatAt,
                Device = c.Device != null ? new
                {
                    c.Device.Id,
                    c.Device.MacAddress,
                    c.Device.Status,
                    c.Device.Metadata,
                    c.Device.LastSeenAt
                } : null
            })
            .ToListAsync();
        return Results.Ok(connections);
    })
    .WithName("GetAllDeviceConnections")
    .WithTags("Admin");
}

// Fallback to index.html for SPA routing
// index.html 引用的是未加指纹的资源路径，且会随每次发布变化，因此禁止强缓存，保证升级后立即生效
app.MapFallbackToFile("index.html", new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
});

app.Logger.LogInformation("Verdure MCP Server started");

app.Run();

// 限流辅助：只对 MCP 端点限流（形如 /all/mcp、/mcp、/voice/mcp，含尾斜杠）
static bool IsMcpRequest(HttpRequest request)
{
    var path = request.Path.Value ?? string.Empty;
    return path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/mcp/", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase);
}

// 限流分区的键：优先 API token（按密钥计费/限额），其次用户，最后回退到客户端 IP
static string ResolveRateLimitKey(HttpContext context)
{
    var headers = context.Request.Headers;

    var authorization = headers.Authorization.FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(authorization) &&
        authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return "token:" + authorization["Bearer ".Length..].Trim();
    }

    foreach (var headerName in new[] { "X-Api-Key", "X-Api-Token" })
    {
        var value = headers[headerName].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(value))
        {
            return "token:" + value.Trim();
        }
    }

    var queryToken = context.Request.Query["access_token"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(queryToken))
    {
        return "token:" + queryToken.Trim();
    }

    var userId = headers["X-User-Id"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(userId))
    {
        return "user:" + userId;
    }

    return "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
}

// Request models for admin endpoints
public record SendMessageRequest(string UserId, object Message);
public record SendToConnectionRequest(string ConnectionId, object Message);
