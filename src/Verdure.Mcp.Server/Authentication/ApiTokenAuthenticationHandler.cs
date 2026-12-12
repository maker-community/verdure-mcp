using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Authentication;

public class ApiTokenAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ITokenValidationService _tokenValidationService;
    private readonly AuthenticationSettings _authSettings;

    public ApiTokenAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ITokenValidationService tokenValidationService,
        IOptions<AuthenticationSettings> authSettings)
        : base(options, logger, encoder)
    {
        _tokenValidationService = tokenValidationService;
        _authSettings = authSettings.Value;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        try
        {
            var token = ExtractToken();
            if (string.IsNullOrEmpty(token))
            {
                if (!_authSettings.RequireToken)
                {
                    // 允许匿名（RequireToken=false 时不拦截，是否放行由终结点授权策略决定）
                    return AuthenticateResult.NoResult();
                }

                // Treat missing token as an explicit authentication failure so the pipeline
                // produces a 401 challenge response rather than silently continuing.
                return AuthenticateResult.Fail("Missing API token");
            }

            var apiToken = await _tokenValidationService.GetTokenAsync(token, Context.RequestAborted);
            if (apiToken == null || !apiToken.IsActive)
            {
                Logger.LogInformation("API token 校验失败：未找到或已停用（来源 {Path}）", Request.Path);
                return AuthenticateResult.Fail("Invalid API token");
            }

            if (apiToken.ExpiresAt.HasValue && apiToken.ExpiresAt.Value < DateTime.UtcNow)
            {
                Logger.LogInformation("API token 已过期：{TokenName}（{ExpiresAt:u}）", apiToken.Name, apiToken.ExpiresAt);
                return AuthenticateResult.Fail("API token expired");
            }

            // MCP 状态化会话要求认证用户必须带 NameIdentifier/sub 声明（非空）。
            // 无归属用户的 token（如管理员在开发端点直接创建）回退到 token Id，保证会话标识稳定非空。
            var identityValue = string.IsNullOrWhiteSpace(apiToken.UserId)
                ? apiToken.Id.ToString()
                : apiToken.UserId;

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, identityValue),
                new Claim("sub", identityValue),
                new Claim("token_name", apiToken.Name ?? string.Empty),
                new Claim("auth_type", "apitoken")
            };

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, Scheme.Name);

            // 记录最后使用时间（内部按 1 分钟节流，避免每次请求都写库）
            try
            {
                await _tokenValidationService.TouchTokenAsync(apiToken, Context.RequestAborted);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "更新 API token 最后使用时间失败");
            }

            return AuthenticateResult.Success(ticket);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "API token authentication failed");
            return AuthenticateResult.Fail("API token authentication error");
        }
    }

    /// <summary>
    /// token 来源优先级：Authorization: Bearer → X-Api-Key / X-Api-Token → ?access_token=
    /// </summary>
    private string? ExtractToken()
    {
        var auth = Request.Headers["Authorization"].FirstOrDefault();
        if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth["Bearer ".Length..].Trim();
        }

        foreach (var headerName in (string[])["X-Api-Key", "X-Api-Token"])
        {
            var headerValue = Request.Headers[headerName].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerValue))
            {
                return headerValue.Trim();
            }
        }

        var queryToken = Request.Query["access_token"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(queryToken) ? null : queryToken.Trim();
    }
}
