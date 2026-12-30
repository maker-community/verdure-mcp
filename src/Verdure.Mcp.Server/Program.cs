using Microsoft.AspNetCore.DataProtection;
using Hangfire;
using Hangfire.PostgreSql;
using Verdure.Mcp.Shared.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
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
if (builder.Configuration["KeysDirectory"] is { Length: > 0 } keysDirectory)
{
    var keys = new DirectoryInfo(keysDirectory);
    var webRoot = builder.Environment.WebRootPath ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
    if (!Path.IsPathFullyQualified(keysDirectory) ||
        !Path.IsPathRooted(Path.GetRelativePath(webRoot, keys.FullName)) &&
        !Path.GetRelativePath(webRoot, keys.FullName).StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new InvalidOperationException("KeysDirectory must be an absolute path outside wwwroot.");
    builder.Services.AddDataProtection()
        .SetApplicationName("Verdure.Mcp.Server")
        .PersistKeysToFileSystem(keys);
}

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

// Respect explicit pool limits supplied by deployment.
var dbSettings = new Npgsql.NpgsqlConnectionStringBuilder(
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("DefaultConnection is required."));
if (!dbSettings.ShouldSerialize("Maximum Pool Size")) dbSettings.MaxPoolSize = 15;
if (!dbSettings.ShouldSerialize("Connection Idle Lifetime")) dbSettings.ConnectionIdleLifetime = 120;
dbSettings.ApplicationName ??= "Verdure.Mcp";
var connectionString = dbSettings.ConnectionString;
builder.Services.AddDbContext<McpDbContext>(options =>
    options.UseNpgsql(connectionString,
        b => b.MigrationsAssembly("Verdure.Mcp.Server")));

builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(storage => storage.UseNpgsqlConnection(connectionString),
        new PostgreSqlStorageOptions { QueuePollInterval = TimeSpan.FromSeconds(5) }));
builder.Services.AddHangfireServer(options =>
{
    options.WorkerCount = builder.Configuration.GetValue("Hangfire:WorkerCount", 2);
    // MusicTool schedules device playback one second after the response.
    options.SchedulePollingInterval = TimeSpan.FromSeconds(1);
});

// Add HTTP context accessor
builder.Services.AddHttpContextAccessor();

// Add infrastructure services
// 生图服务：默认走阿里云百炼（通义万相），可通过 ImageGeneration:Provider=Azure 切回 Azure OpenAI
builder.Services.Configure<ImageGenerationSettings>(
    builder.Configuration.GetSection(ImageGenerationSettings.SectionName));
builder.Services.AddHttpClient();

var imageGenerationProvider = builder.Configuration[$"{ImageGenerationSettings.SectionName}:Provider"] ?? "Alibaba";
if (string.Equals(imageGenerationProvider, "OpenAICompatible", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<IImageGenerationService, OpenAICompatibleImageService>(client =>
    {
        client.Timeout = TimeSpan.FromMinutes(5);
        client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}
else if (string.Equals(imageGenerationProvider, "Azure", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IImageGenerationService, ImageGenerationService>();
}
else
{
    builder.Services.AddScoped<IImageGenerationService, AlibabaImageGenerationService>();
}
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<ImageQuota>();
builder.Services.AddScoped<ITokenValidationService, TokenValidationService>();
builder.Services.AddScoped<IMcpServiceService, McpServiceService>();
builder.Services.AddScoped<IImageStorageService, ImageStorageService>();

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
// 对话默认走 DeepSeek（Responses API，OpenAI 兼容）；未配置 ApiKey 时 AgentOrchestrationService 回退到内置模板回复
builder.Services.Configure<AiChatSettings>(
    builder.Configuration.GetSection(AiChatSettings.SectionName));
var aiChatSettings = builder.Configuration.GetSection(AiChatSettings.SectionName).Get<AiChatSettings>();
if (aiChatSettings is not null &&
    aiChatSettings.Provider.Equals("DeepSeek", StringComparison.OrdinalIgnoreCase) &&
    !string.IsNullOrWhiteSpace(aiChatSettings.DeepSeek.ApiKey))
{
    builder.Services.AddSingleton<IChatClient>(_ =>
    {
        var options = new ResponsesClientOptions
        {
            Endpoint = new Uri(aiChatSettings.DeepSeek.Endpoint)
        };
        var responsesClient = new ResponsesClient(new ApiKeyCredential(aiChatSettings.DeepSeek.ApiKey), options);
        return responsesClient.AsIChatClient(aiChatSettings.DeepSeek.Model);
    });
}
builder.Services.AddScoped<IAgentOrchestrationService, AgentOrchestrationService>();
builder.Services.AddScoped<ChatRoomSeeder>();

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
if (keycloakSettings == null || string.IsNullOrWhiteSpace(keycloakSettings.RealmAuthority) ||
    string.IsNullOrWhiteSpace(keycloakSettings.ClientId))
    throw new InvalidOperationException("Configure Keycloak Authority, Realm and ClientId.");

Website.Configure(builder.Services, keycloakSettings);
builder.Services.AddAuthentication(options =>
    {
        // Use policy selector as the default authenticate scheme so each request
        // will use the website cookie, JWT or API token as appropriate.
        options.DefaultAuthenticateScheme = "McpSelector";
        options.DefaultScheme = "McpSelector";
        // Only website endpoints may challenge with the browser cookie scheme.
        options.DefaultChallengeScheme = "McpSelector";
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
        if (context.GetEndpoint()?.Metadata.GetMetadata<Website>() != null) return Website.Cookie;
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
        policy.RequireAuthenticatedUser().RequireAssertion(context =>
            context.User.IsInRole("admin") ||
            context.User.IsInRole("Admin") ||
            context.User.Claims.Any(c =>
                c.Type == System.Security.Claims.ClaimTypes.Role &&
                c.Value.Equals("admin", StringComparison.OrdinalIgnoreCase))));
});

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

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);

// Trust forwarded protocol only from a configured reverse proxy.
if (builder.Configuration["Website:KnownProxy"] is string proxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    });
}
var app = builder.Build();
if (builder.Configuration["Website:KnownProxy"] != null) app.UseForwardedHeaders();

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
        app.Logger.LogCritical(ex, "Could not apply database migrations.");
        throw;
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
}

// Configure the HTTP request pipeline
// 压缩中间件必须在任何写入响应体的中间件之前注册
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/tokens") &&
    !ctx.Request.Path.StartsWithSegments("/api/tokens"), branch => branch.UseResponseCompression());

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// Block legacy public configuration mounts from the WebAssembly deployment.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.Value?.StartsWith("/appsettings", StringComparison.OrdinalIgnoreCase) == true)
    {
        ctx.Response.StatusCode = 404;
        return;
    }
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRequestLocalization(new RequestLocalizationOptions()
    .SetDefaultCulture("zh-CN").AddSupportedCultures("zh-CN", "en-US").AddSupportedUICultures("zh-CN", "en-US"));
app.Use(async (ctx, next) =>
{
    if (ctx.GetEndpoint()?.Metadata.GetMetadata<Website>() != null)
        ctx.Response.Headers.CacheControl = "private, no-store";
    await next();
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
app.UseAntiforgery();

// Endpoint authorization replaces Hangfire's localhost-only dashboard filter.
app.MapHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [],
    AppPath = "/dashboard",
    DisplayStorageConnectionString = false
}).WithMetadata(new Website()).RequireAuthorization("AdminPolicy");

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

// Health check endpoint
app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    timestamp = DateTime.UtcNow,
    version = VersionHelpers.ApiDisplayVersion ?? "Unknown"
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
    .WithTags("Admin")
    .RequireAuthorization("AdminPolicy");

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
    .WithTags("Admin")
    .RequireAuthorization("AdminPolicy");

    app.MapPost("/admin/device/send-to-connection", async (
        SendToConnectionRequest request,
        IHubContext<DeviceHub> hubContext) =>
    {
        var messageJson = System.Text.Json.JsonSerializer.Serialize(request.Message);
        await hubContext.Clients.Client(request.ConnectionId).SendAsync("CustomMessage", messageJson);
        return Results.Ok(new { success = true, connectionId = request.ConnectionId, message = request.Message });
    })
    .WithName("SendMessageToConnection")
    .WithTags("Admin")
    .RequireAuthorization("AdminPolicy");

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
    .WithTags("Admin")
    .RequireAuthorization("AdminPolicy");
}

Website.Map(app);

app.Logger.LogInformation("Verdure MCP Server started");

app.Run();

// Request models for admin endpoints
public record SendMessageRequest(string UserId, object Message);
public record SendToConnectionRequest(string ConnectionId, object Message);
