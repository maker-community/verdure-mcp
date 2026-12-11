using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// DeepSeek 官方语音合成：POST {Endpoint}/v1/tools/tts
/// 请求体 {"text","voice_id","format":"wav","filter_markdown":true}，响应体为音频流（audio/wav）。
/// </summary>
public class DeepSeekTtsProvider : ITtsProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // 429 限流 / 503 繁忙 / 504 超时 可重试
    private static readonly HttpStatusCode[] RetryableStatuses =
    [
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];

    private readonly TtsSettings _settings;
    private readonly AiChatSettings _aiChatSettings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DeepSeekTtsProvider> _logger;

    public DeepSeekTtsProvider(
        IOptions<TtsSettings> settings,
        IOptions<AiChatSettings> aiChatSettings,
        IHttpClientFactory httpClientFactory,
        ILogger<DeepSeekTtsProvider> logger)
    {
        _settings = settings.Value;
        _aiChatSettings = aiChatSettings.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => "DeepSeek";

    public string NativeFormat => "wav";

    private string EffectiveApiKey =>
        string.IsNullOrWhiteSpace(_settings.DeepSeek.ApiKey)
            ? _aiChatSettings.DeepSeek.ApiKey
            : _settings.DeepSeek.ApiKey;

    public async Task<TtsSynthesisResult> SynthesizeAsync(
        string text,
        TtsSynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(EffectiveApiKey))
        {
            return TtsSynthesisResult.Fail("未配置 Tts:DeepSeek:ApiKey（或 AiChat:DeepSeek:ApiKey）");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return TtsSynthesisResult.Fail("要朗读的文本不能为空");
        }

        var payload = new
        {
            text,
            voice_id = string.IsNullOrWhiteSpace(options.VoiceId) ? _settings.DeepSeek.VoiceId : options.VoiceId,
            // DeepSeek 只支持 wav / pcm，这里固定要 wav，需要其它格式由 TtsService 用 ffmpeg 转码
            format = "wav",
            filter_markdown = _settings.DeepSeek.FilterMarkdown
        };

        var client = _httpClientFactory.CreateClient(nameof(DeepSeekTtsProvider));
        var url = $"{_settings.DeepSeek.Endpoint.TrimEnd('/')}/v1/tools/tts";
        var attempts = 0;

        while (true)
        {
            attempts++;
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", EffectiveApiKey);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(_settings.DeepSeek.TimeoutSeconds, 10)));

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(timeout.Token);
                    if (attempts < 3 && RetryableStatuses.Contains(response.StatusCode))
                    {
                        _logger.LogWarning("DeepSeek TTS 暂时失败 ({Status})，第 {Attempt} 次重试", (int)response.StatusCode, attempts);
                        await Task.Delay(TimeSpan.FromSeconds(attempts), cancellationToken);
                        continue;
                    }

                    return TtsSynthesisResult.Fail($"DeepSeek TTS 失败 ({(int)response.StatusCode}): {Truncate(body, 300)}");
                }

                var audio = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (audio.Length == 0)
                {
                    return TtsSynthesisResult.Fail("DeepSeek TTS 返回了空音频（可能全文未通过内容审核）");
                }

                _logger.LogInformation(
                    "DeepSeek TTS 合成完成 - voice={Voice}, bytes={Bytes}, 耗时尝试={Attempts}",
                    payload.voice_id, audio.Length, attempts);
                return TtsSynthesisResult.Ok(audio, "wav");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return TtsSynthesisResult.Fail($"DeepSeek TTS 超时（{_settings.DeepSeek.TimeoutSeconds}s）");
            }
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
