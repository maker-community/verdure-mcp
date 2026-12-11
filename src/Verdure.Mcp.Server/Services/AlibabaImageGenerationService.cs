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
/// 百炼文生图只支持异步调用：先提交任务拿到 task_id，再轮询任务状态获取图片 URL（有效期 24 小时），
/// 因此这里会下载图片并转成 base64，复用上层现有的图片存储流程。
/// 百炼存在两套协议（见 text-to-image-v2-api-reference）：
///   - wan2.6：/api/v1/services/aigc/image-generation/generation，body 为 input.messages[]，结果为 output.choices[].message.content[].image
///   - wan2.5 及以下：/api/v1/services/aigc/text2image/image-synthesis，body 为 input.prompt，结果为 output.results[].url
/// </summary>
public class AlibabaImageGenerationService : IImageGenerationService
{
    private const string LegacySubmitPath = "/api/v1/services/aigc/text2image/image-synthesis";
    private const string Wan26SubmitPath = "/api/v1/services/aigc/image-generation/generation";
    private const string TaskPath = "/api/v1/tasks/{0}";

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

    /// <summary>
    /// wan2.6 使用新版 messages 协议，wan2.5 及以下使用旧版 prompt 协议
    /// </summary>
    private bool IsWan26 => _settings.Model.StartsWith("wan2.6", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// wan2.5/wan2.6 对总像素面积有约束，使用文档推荐分辨率；wan2.2 及以下单边 [512,1440] 约束较宽
    /// </summary>
    private bool UsesModernResolutions =>
        IsWan26 || _settings.Model.StartsWith("wan2.5", StringComparison.OrdinalIgnoreCase);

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
        var negativePrompt = string.IsNullOrWhiteSpace(_settings.NegativePrompt) ? null : _settings.NegativePrompt;

        object payload = IsWan26
            ? new
            {
                model = _settings.Model,
                input = new
                {
                    // 新版协议：仅支持单轮对话，content 里只放一个 text
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = new[] { new { text = prompt } }
                        }
                    }
                },
                parameters = new
                {
                    negative_prompt = negativePrompt,
                    size,
                    n = 1,
                    prompt_extend = _settings.PromptExtend,
                    watermark = _settings.Watermark
                }
            }
            : new
            {
                model = _settings.Model,
                input = new
                {
                    prompt,
                    negative_prompt = negativePrompt
                },
                parameters = new
                {
                    size,
                    n = 1,
                    prompt_extend = _settings.PromptExtend,
                    watermark = _settings.Watermark
                }
            };

        var submitPath = IsWan26 ? Wan26SubmitPath : LegacySubmitPath;
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(submitPath))
        {
            Content = JsonContent.Create(payload, options: RequestJsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
        // 百炼文生图仅支持异步调用，缺少该头会报 "current user api does not support synchronous calls"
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

            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(string.Format(TaskPath, taskId)));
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
                    return ExtractImageUrl(output) ?? throw new InvalidOperationException($"生图任务成功但未返回图片地址: {body}");

                case "FAILED":
                case "CANCELED":
                case "UNKNOWN":
                {
                    // 任务级错误码可能在 output 里，也可能在根节点
                    var root = document.RootElement;
                    var code = ReadString(output, "code") ?? ReadString(root, "code");
                    var message = ReadString(output, "message") ?? ReadString(root, "message");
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

    /// <summary>
    /// 兼容两套结果结构：
    /// wan2.6 -> output.choices[].message.content[].image；wan2.5 及以下 -> output.results[].url
    /// </summary>
    private static string? ExtractImageUrl(JsonElement output)
    {
        if (output.TryGetProperty("results", out var results) &&
            results.ValueKind == JsonValueKind.Array &&
            results.GetArrayLength() > 0 &&
            ReadString(results[0], "url") is { Length: > 0 } legacyUrl)
        {
            return legacyUrl;
        }

        if (output.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (ReadString(item, "image") is { Length: > 0 } imageUrl)
                {
                    return imageUrl;
                }
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private string BuildUrl(string path) => $"{_settings.BaseUrl.TrimEnd('/')}{path}";

    /// <summary>
    /// 把上层（DALL-E 风格）的尺寸换算成百炼文档推荐的分辨率，避免触发像素面积/单边约束报错。
    /// </summary>
    private string NormalizeSize(string? size)
    {
        var (width, height) = ParseSize(size);
        if (width <= 0 || height <= 0)
        {
            return UsesModernResolutions ? "1280*1280" : "1024*1024";
        }

        if (width == height)
        {
            return UsesModernResolutions ? "1280*1280" : "1024*1024";
        }

        return width > height
            ? (UsesModernResolutions ? "1696*960" : "1280*720")
            : (UsesModernResolutions ? "960*1696" : "720*1280");
    }

    private static (int Width, int Height) ParseSize(string? size)
    {
        if (string.IsNullOrWhiteSpace(size))
        {
            return (0, 0);
        }

        var parts = size.Trim().ToLowerInvariant().Split('x', '*');
        return parts.Length == 2 &&
               int.TryParse(parts[0], out var width) &&
               int.TryParse(parts[1], out var height)
            ? (width, height)
            : (0, 0);
    }
}
