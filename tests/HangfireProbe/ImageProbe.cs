using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Services;
using Verdure.Mcp.Server.Settings;

internal sealed class ImageProbe : HttpMessageHandler
{
    const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
    int count;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = data.RootElement;
        if (request.RequestUri!.AbsoluteUri != "https://example.invalid/v1/images/generations"
            || request.Headers.Authorization?.ToString() != "Bearer fixture"
            || request.Method != HttpMethod.Post || body.GetProperty("model").GetString() != "gpt-image-2.6"
            || body.GetProperty("size").GetString() != "1024x1024" || body.GetProperty("n").GetInt32() != 1)
            throw new Exception("Unexpected image request");
        return count++ switch
        {
            0 => new(HttpStatusCode.OK) { Content = JsonContent.Create(new {data = new[]{new {b64_json = Png}}}) },
            1 => new(HttpStatusCode.Unauthorized) { Content = new StringContent("fixture") },
            _ => new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") }
        };
    }

    public static async Task Check()
    {
        using var http = new HttpClient(new ImageProbe());
        var service = new OpenAICompatibleImageService(http, Options.Create(new ImageGenerationSettings
        {
            OpenAICompatible = new() { ApiKey = "fixture", Model = "gpt-image-2.6", BaseUrl = "https://example.invalid/v1/" }
        }));
        var result = await service.GenerateImageAsync("test");
        var denied = await service.GenerateImageAsync("test");
        var empty = await service.GenerateImageAsync("test");
        if (!result.Success || result.ImageBase64 != Png || !result.PreferStoredUrl || denied.Success ||
            denied.ErrorMessage?.Contains("fixture") == true || empty.Success)
            throw new Exception("Image response check failed");
        Console.WriteLine("OpenAI image adapter passed");
    }
}
