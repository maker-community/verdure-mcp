using System.Net.Http.Headers;
using System.Security;
using System.Text;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// Azure 语音合成（REST 接口）。
/// 不使用 Cognitive Services SDK：SDK 的原生库不支持 Alpine/musl，而 REST 接口纯 HttpClient 即可，便于容器化。
/// </summary>
public class AzureSpeechTtsProvider : ITtsProvider
{
    private readonly TtsSettings _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AzureSpeechTtsProvider> _logger;

    public AzureSpeechTtsProvider(
        IOptions<TtsSettings> settings,
        IHttpClientFactory httpClientFactory,
        ILogger<AzureSpeechTtsProvider> logger)
    {
        _settings = settings.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => "AzureSpeech";

    public string NativeFormat => DetectFormat(_settings.AzureSpeech.OutputFormat);

    public async Task<TtsSynthesisResult> SynthesizeAsync(
        string text,
        TtsSynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        var settings = _settings.AzureSpeech;
        if (string.IsNullOrWhiteSpace(settings.SubscriptionKey))
        {
            return TtsSynthesisResult.Fail("未配置 Tts:AzureSpeech:SubscriptionKey");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return TtsSynthesisResult.Fail("要朗读的文本不能为空");
        }

        var voice = string.IsNullOrWhiteSpace(options.VoiceId) ? settings.VoiceName : options.VoiceId;
        var ssml = $"""
            <speak version='1.0' xml:lang='{SecurityElement.Escape(settings.Language)}'>
              <voice name='{SecurityElement.Escape(voice)}'>{SecurityElement.Escape(text)}</voice>
            </speak>
            """;

        var url = $"https://{settings.Region}.tts.speech.microsoft.com/cognitiveservices/v1";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(ssml, Encoding.UTF8, "application/ssml+xml")
        };
        request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", settings.SubscriptionKey);
        request.Headers.TryAddWithoutValidation("X-Microsoft-OutputFormat", settings.OutputFormat);
        request.Headers.TryAddWithoutValidation("User-Agent", "VerdureMcpServer");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(settings.TimeoutSeconds, 10)));

        try
        {
            var client = _httpClientFactory.CreateClient(nameof(AzureSpeechTtsProvider));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                return TtsSynthesisResult.Fail($"Azure TTS 失败 ({(int)response.StatusCode}): {body[..Math.Min(body.Length, 300)]}");
            }

            var audio = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (audio.Length == 0)
            {
                return TtsSynthesisResult.Fail("Azure TTS 返回了空音频");
            }

            _logger.LogInformation("Azure TTS 合成完成 - voice={Voice}, bytes={Bytes}", voice, audio.Length);
            return TtsSynthesisResult.Ok(audio, NativeFormat);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return TtsSynthesisResult.Fail($"Azure TTS 超时（{settings.TimeoutSeconds}s）");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Azure TTS 调用失败");
            return TtsSynthesisResult.Fail(ex.Message);
        }
    }

    private static string DetectFormat(string outputFormat)
    {
        if (outputFormat.Contains("mp3", StringComparison.OrdinalIgnoreCase))
        {
            return "mp3";
        }

        if (outputFormat.Contains("riff", StringComparison.OrdinalIgnoreCase) ||
            outputFormat.Contains("wav", StringComparison.OrdinalIgnoreCase))
        {
            return "wav";
        }

        return outputFormat.Contains("raw", StringComparison.OrdinalIgnoreCase) ? "pcm" : "mp3";
    }
}
