using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using System.Net;

namespace Verdure.Mcp.Web.Services;

/// <summary>
/// Custom authorization message handler that configures itself automatically
/// and handles authentication expiration by redirecting to login
/// </summary>
public class CustomAuthorizationMessageHandler : AuthorizationMessageHandler
{
    private readonly NavigationManager _navigation;
    private readonly ILogger<CustomAuthorizationMessageHandler> _logger;

    /// <summary>
    /// 请求 API 需要申请的 scope。必须与 Program.cs 中 OIDC 的 DefaultScopes 保持一致，
    /// 其中 offline_access 用于获取 refresh_token（否则 access_token 过期后只能重新登录）。
    /// </summary>
    internal static readonly string[] RequiredScopes = ["openid", "profile", "email", "offline_access"];

    public CustomAuthorizationMessageHandler(
        IAccessTokenProvider provider,
        NavigationManager navigation,
        ILogger<CustomAuthorizationMessageHandler> logger)
        : base(provider, navigation)
    {
        _navigation = navigation;
        _logger = logger;

        // Configure authorized URLs - only authorize requests to the API
        // The base address will be configured by the HttpClient factory
        ConfigureHandler(
            authorizedUrls: new[] { navigation.BaseUri },
            scopes: RequiredScopes);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await base.SendAsync(request, cancellationToken);

            // Handle 401 Unauthorized - redirect to login
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Received 401 Unauthorized, redirecting to login");
                _navigation.NavigateTo("authentication/login", forceLoad: true);
            }

            return response;
        }
        catch (AccessTokenNotAvailableException ex)
        {
            // Token is not available or expired - redirect to authentication flow
            _logger.LogWarning("Access token not available, redirecting to login");
            ex.Redirect();
            throw;
        }
    }
}
