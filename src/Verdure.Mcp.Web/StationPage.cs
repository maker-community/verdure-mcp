using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using System.Globalization;

namespace Verdure.Mcp.Web;

public abstract class StationPage : ComponentBase
{
    [CascadingParameter] public HttpContext Http { get; set; } = default!;
    protected ClaimsPrincipal User => Http.User;
    protected bool SignedIn => User.Identity?.IsAuthenticated == true;
    protected string Subject => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
    protected bool Admin => User.Claims.Any(c => c.Type == ClaimTypes.Role && c.Value.Equals("admin", StringComparison.OrdinalIgnoreCase));
    protected static bool Chinese => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    protected static string T(string zh, string en) => Chinese ? zh : en;
    protected static bool WebLink(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
}
