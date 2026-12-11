using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 阿里云百炼（DashScope / 通义万相）文生图实现。
/// 百炼文生图只支持异步调用：先提交任务拿到 task_id，再轮询任务状态获取图片 URL（有效期约 24 小时），
/// 因此这里会下载图片并转成 base64，复用上层现有的图片存储流程。
/// </summary>
public class AlibabaImageGenerationService : IImageGenerationService
{
    private const string SubmitPath = "/api/v1/services/aigc/text2image/image-synthesis";

    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AlibabaImageSettings _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AlibabaImageGenerationService> _logger;

    public AlibabaImageGenerationService(
        IOptions<ImageGenerationSettings> settings,
        IHttpClientFactory httpClientFactory,
        ILogger<AlibabaImageGenerationService> logger)
    {
        _settings = settings.Value.Alibaba;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<ImageGenerationResult> GenerateImageAsync(
        string prompt,
        string? size = null,
        string? quality = null,
        string? style = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            return new ImageGenerationResult
            {
                Success = false,
                ErrorMessage = "未配置 ImageGeneration:Alibaba:ApiKey（环境变量 ImageGeneration__Alibaba__ApiKey）"
            };
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return new ImageGenerationResult { Success = false, ErrorMessage = "提示词不能为空" };
        }

        var effectiveSize = NormalizeSize(size);
        try
        {
            var client = _httpClientFactory.CreateClient(nameof(AlibabaImageGenerationService));
            var taskId = await SubmitTaskAsync(client, prompt, effectiveSize, cancellationToken);
            var imageUrl = await WaitForImageUrlAsync(client, taskId, cancellationToken);
            var imageBytes = await client.GetByteArrayAsync(imageUrl, cancellationToken);

            _logger.LogInformation(
                "百炼生图完成 - TaskId: {TaskId}, Model: {Model}, Size: {Size}, Bytes: {Bytes}",
                taskId, _settings.Model, effectiveSize, imageBytes.Length);

            return new ImageGenerationResult
            {
                Success = true,
                ImageBase64 = Convert.ToBase64String(imageBytes),
                ImageUrl = imageUrl
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "百炼生图失败，提示词: {Prompt}", prompt);
            return new ImageGenerationResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    private async Task<string> SubmitTaskAsync(
        HttpClient client,
        string prompt,
        string size,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            model = _settings.Model,
            input = new
            {
                prompt,
                negative_prompt = string.IsNullOrWhiteSpace(_settings.NegativePrompt) ? null : _settings.NegativePrompt
            },
            parameters = new
            {
                size,
                n = 1,
                prompt_extend = _settings.PromptExtend,
                watermark = _settings.Watermark
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(SubmitPath))
        {
            Content = JsonContent.Create(payload, options: RequestJsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
        // 百炼文生图仅支持异步调用，必须显式声明
        request.Headers.TryAddWithoutValidation("X-DashScope-Async", "enable");

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"提交生图任务失败 ({(int)response.StatusCode}): {body}");
        }

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("output", out var output) ||
            !output.TryGetProperty("task_id", out var taskIdElement) ||
            taskIdElement.GetString() is not { Length: > 0 } taskId)
        {
            throw new InvalidOperationException($"提交生图任务失败，未返回 task_id: {body}");
        }

        _logger.LogInformation("百炼生图任务已提交 - TaskId: {TaskId}, Model: {Model}", taskId, _settings.Model);
        return taskId;
    }

    private async Task<string> WaitForImageUrlAsync(
        HttpClient client,
        string taskId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(_settings.TimeoutSeconds, 10));
        var interval = TimeSpan.FromSeconds(Math.Max(_settings.PollIntervalSeconds, 1));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl($"/api/v1/tasks/{taskId}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);

            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"查询生图任务失败 ({(int)response.StatusCode}): {body}");
            }

            using var document = JsonDocument.Parse(body);
            var output = document.RootElement.GetProperty("output");
            var status = output.TryGetProperty("task_status", out var statusElement) ? statusElement.GetString() : null;

            switch (status)
            {
                case "SUCCEEDED":
                    if (output.TryGetProperty("results", out var results) &&
                        results.ValueKind == JsonValueKind.Array &&
                        results.GetArrayLength() > 0 &&
                        results[0].TryGetProperty("url", out var urlElement) &&
                        urlElement.GetString() is { Length: > 0 } url)
                    {
                        return url;
                    }

                    throw new InvalidOperationException($"生图任务成功但未返回图片地址: {body}");

                case "FAILED":
                case "CANCELED":
                case "UNKNOWN":
                {
                    var code = output.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
                    var message = output.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
                    throw new InvalidOperationException($"生图任务失败 ({status}, {code}): {message ?? body}");
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"生图任务 {taskId} 超时（{_settings.TimeoutSeconds}s），最后状态: {status ?? "未知"}");
            }

            await Task.Delay(interval, cancellationToken);
        }
    }

    private string BuildUrl(string path) => $"{_settings.BaseUrl.TrimEnd('/')}{path}";

    /// <summary>
    /// 百炼尺寸使用 1024*1024 形式；把上层（DALL-E 风格）的尺寸映射到百炼支持的常见比例。
    /// </summary>
    private static string NormalizeSize(string? size) => size?.Trim().ToLowerInvariant() switch
    {
        "1792x1024" or "1280x720" or "1280*720" => "1280*720",
        "1024x1792" or "720x1280" or "720*1280" => "720*1280",
        _ => "1024*1024"
    };
}
