using Microsoft.AspNetCore.Http.HttpResults;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Localization;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Settings;
using Verdure.Mcp.Shared.Models;

namespace Verdure.Mcp.Server.Extensions;

internal sealed class Website
{
    public const string Cookie = "Website";
    private const string Oidc = "KeycloakWeb";

    public static void Configure(IServiceCollection services, KeycloakSettings settings)
    {
        var issuer = new Uri(settings.RealmAuthority);
        if (issuer.Scheme != Uri.UriSchemeHttps && (settings.RequireHttpsMetadata || !issuer.IsLoopback))
            throw new InvalidOperationException("Keycloak requires HTTPS outside loopback.");
        services.AddRazorComponents();
        services.AddLocalization();
        services.AddAuthentication()
            .AddCookie(Cookie, o =>
            {
                o.Cookie.Name = "Verdure.Mcp.Session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = settings.RequireHttpsMetadata ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                o.LoginPath = "/authentication/login";
                o.ExpireTimeSpan = TimeSpan.FromMinutes(15);
                o.SlidingExpiration = false;
                o.Events.OnRedirectToAccessDenied = c =>
                {
                    c.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(Oidc, o =>
            {
                o.SignInScheme = Cookie;
                o.Authority = settings.RealmAuthority;
                o.ClientId = settings.ClientId;
                o.ClientSecret = settings.ClientSecret;
                o.RequireHttpsMetadata = settings.RequireHttpsMetadata;
                o.CallbackPath = "/authentication/login-callback";
                o.SignedOutCallbackPath = "/authentication/logout-callback";
                o.ResponseType = "code";
                o.ResponseMode = "query";
                o.UsePkce = true;
                o.MapInboundClaims = false;
                o.Scope.Add("email");
                o.SaveTokens = true;
                if (!settings.RequireHttpsMetadata && new Uri(settings.RealmAuthority).IsLoopback)
                {
                    o.NonceCookie.SameSite = o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                    o.NonceCookie.SecurePolicy = o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                }
                o.Events.OnTicketReceived = async ticket =>
                {
                    var props = ticket.Properties!;
                    var id = ticket.Principal!;
                    var sub = id.FindFirstValue("sub");
                    var config = await o.ConfigurationManager!.GetConfigurationAsync(ticket.HttpContext.RequestAborted);
                    var access = await new JsonWebTokenHandler().ValidateTokenAsync(props.GetTokenValue("access_token"),
                        new TokenValidationParameters
                        {
                            ValidIssuer = settings.RealmAuthority,
                            ValidAudience = settings.Audience ?? settings.ClientId,
                            IssuerSigningKeys = config.SigningKeys,
                            ValidateIssuerSigningKey = true,
                            ClockSkew = TimeSpan.FromSeconds(30)
                        });
                    if (!access.IsValid || string.IsNullOrEmpty(sub) || access.ClaimsIdentity.FindFirst("sub")?.Value != sub)
                    {
                        ticket.Fail("Invalid access token or subject");
                        return;
                    }
                    var logger = ticket.HttpContext.RequestServices.GetRequiredService<ILogger<Website>>();
                    await AuthenticationExtensions.MapRoles(access.ClaimsIdentity, settings.ClientId, logger);
                    var identity = new ClaimsIdentity(Cookie);
                    identity.AddClaim(new(ClaimTypes.NameIdentifier, sub));
                    identity.AddClaim(new(ClaimTypes.Name, id.FindFirstValue("preferred_username") ?? id.FindFirstValue("name") ?? sub));
                    if (id.FindFirstValue("email") is string email) identity.AddClaim(new(ClaimTypes.Email, email));
                    identity.AddClaims(access.ClaimsIdentity.FindAll(ClaimTypes.Role));
                    ticket.Principal = new ClaimsPrincipal(identity);
                    props.StoreTokens([new AuthenticationToken { Name = "id_token", Value = props.GetTokenValue("id_token")! }]);
                    var expiry = DateTimeOffset.UtcNow.AddMinutes(15);
                    props.ExpiresUtc = access.SecurityToken.ValidTo < expiry.UtcDateTime ? access.SecurityToken.ValidTo : expiry;
                    props.AllowRefresh = false;
                };
                o.Events.OnRemoteFailure = ctx =>
                {
                    ctx.HandleResponse();
                    ctx.Response.StatusCode = 401;
                    return Task.CompletedTask;
                };
            });
    }

    public static void Map(WebApplication app)
    {
        app.MapRazorComponents<Web.App>().WithMetadata(new Website());
        app.MapGet("/authentication/login", (string? returnUrl) =>
            Results.Challenge(new AuthenticationProperties
            {
                RedirectUri = LocalRedirect(returnUrl, "/dashboard")
            }, [Oidc]));
        var actions = app.MapGroup("").WithMetadata(new Website());
        actions.MapPost("/language", async (HttpContext ctx, IAntiforgery csrf) =>
        {
            if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
            var form = await ctx.Request.ReadFormAsync();
            var options = new CookieOptions { HttpOnly = true, Secure = ctx.Request.IsHttps,
                SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromDays(365), Path = "/" };
            if (form["theme"].ToString() is "light" or "dark" or "auto")
                ctx.Response.Cookies.Append("mcp.theme", form["theme"].ToString(), options);
            else
            {
                var culture = form["culture"] == "en-US" ? "en-US" : "zh-CN";
                ctx.Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName,
                    CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)), options);
            }
            return Results.LocalRedirect(LocalRedirect(form["path"], "/"));
        });
        actions.MapPost("/account/logout", async (HttpContext ctx, IAntiforgery csrf) =>
        {
            if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
            return Results.SignOut(new AuthenticationProperties { RedirectUri = "/" }, [Oidc, Cookie]);
        }).RequireAuthorization();
        actions.MapPost("/account/revoke/{id:guid}", async (Guid id, HttpContext ctx, IAntiforgery csrf, ITokenValidationService tokens) =>
        {
            if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
            if (!await tokens.RevokeTokenAsync(id, ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!, ctx.RequestAborted))
                return Results.NotFound();
            return Results.Redirect("/tokens");
        }).RequireAuthorization();
        var admin = actions.MapGroup("/manage").RequireAuthorization("AdminPolicy");
        admin.MapPost("/delete/{id:guid}", async (Guid id, HttpContext ctx, IAntiforgery csrf, IMcpServiceService services) =>
        {
            if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
            if (!await services.DeleteServiceAsync(id, ctx.RequestAborted)) return Results.NotFound();
            return Results.Redirect("/admin/services");
        });
        admin.MapPost("/save", Save);
    }

    private static string LocalRedirect(string? path, string fallback) =>
        !string.IsNullOrEmpty(path) && RedirectHttpResult.IsLocalUrl(path) ? path : fallback;

    private static async Task<IResult> Save(HttpContext ctx, IAntiforgery csrf, IMcpServiceService services)
    {
        if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var form = await ctx.Request.ReadFormAsync();
        string Field(string key) => form[key].ToString().Trim();
        if (!int.TryParse(Field("order"), out var order) ||
            new[] { "name", "display", "category", "route" }.Any(k => Field(k).Length is 0 or > 200))
            return Results.BadRequest();
        var request = new McpServiceRequest
        {
            Name = Field("name"), DisplayName = Field("display"), Category = Field("category"),
            EndpointRoute = Field("route"), Description = Field("description"),
            Author = Field("author"), Version = Field("version"), IconUrl = Field("icon"),
            DocumentationUrl = Field("docs"), Tags = Field("tags"), DisplayOrder = order,
            IsEnabled = form.ContainsKey("enabled"), IsFree = form.ContainsKey("free")
        };
        if (Field("id") == "")
            await services.CreateServiceAsync(request, ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), ctx.RequestAborted);
        else if (!Guid.TryParse(Field("id"), out var id) ||
                 await services.UpdateServiceAsync(id, request, ctx.RequestAborted) is null)
            return Results.NotFound();
        return Results.Redirect("/admin/services");
    }
}
