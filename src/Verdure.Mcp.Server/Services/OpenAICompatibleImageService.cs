using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

public sealed class OpenAICompatibleImageService(
    HttpClient http, IOptions<ImageGenerationSettings> options) : IImageGenerationService
{
    public async Task<ImageGenerationResult> GenerateImageAsync(string prompt,
        string? size = null, string? quality = null, string? style = null,
        CancellationToken cancellationToken = default)
    {
        var settings = options.Value.OpenAICompatible;
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.Model) ||
            !Uri.TryCreate(settings.BaseUrl.TrimEnd('/') + "/images/generations", UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return Failure("Invalid image provider configuration.", false);

        var dimensions = size switch
        {
            "1792x1024" or "1536x1024" => "1536x1024",
            "1024x1792" or "1024x1536" => "1024x1536",
            _ => "1024x1024"
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        var payload = new Dictionary<string, object>
        {
            ["model"] = settings.Model, ["prompt"] = prompt, ["n"] = 1,
            ["size"] = dimensions, ["output_format"] = "png"
        };
        if (quality == "hd") payload["quality"] = "high";
        request.Content = JsonContent.Create(payload);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return Failure($"Image provider returned HTTP {(int)response.StatusCode}.", (int)response.StatusCode is >= 500 or 408);

            using var json = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("data", out var items) ||
                items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0 ||
                items[0].ValueKind != JsonValueKind.Object)
                return Failure("No image in provider response.");

            var item = items[0];
            if (item.TryGetProperty("b64_json", out var data) && data.ValueKind == JsonValueKind.String &&
                data.TryGetBytesFromBase64(out var bytes) && bytes.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10}))
                return new() { Success = true, PreferStoredUrl = true, ImageBase64 = data.GetString() };

            if (item.TryGetProperty("url", out var link) && link.ValueKind == JsonValueKind.String &&
                Uri.TryCreate(link.GetString(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
                url.UserInfo.Length == 0 && url.AbsoluteUri.Length <= 2000)
                return new() { Success = true, ImageUrl = url.AbsoluteUri };
            return Failure("Unsupported image response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("Image generation timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return Failure("Image provider request or response failed.");
        }
    }

    private static ImageGenerationResult Failure(string message, bool unknown = true) => new() { OutcomeUnknown = unknown, ErrorMessage = message };
}
