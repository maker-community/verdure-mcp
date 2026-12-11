using System.ComponentModel;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Verdure.Mcp.Infrastructure.Services;
using Verdure.Mcp.Server.Services;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Tools;

/// <summary>
/// 把文本合成为语音的 MCP 工具（提供方可在 DeepSeek / Azure Speech 之间切换，输出格式可配置）
/// </summary>
[McpServerToolType]
public class TextToSpeechTool
{
    private readonly ITtsService _ttsService;
    private readonly IAudioStorageService _audioStorageService;
    private readonly IDevicePushService _devicePushService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<TextToSpeechTool> _logger;

    public TextToSpeechTool(
        ITtsService ttsService,
        IAudioStorageService audioStorageService,
        IDevicePushService devicePushService,
        IHttpContextAccessor httpContextAccessor,
        ILogger<TextToSpeechTool> logger)
    {
        _ttsService = ttsService;
        _audioStorageService = audioStorageService;
        _devicePushService = devicePushService;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    [McpServerTool(Name = "text_to_speech")]
    [Description("将文本合成为语音并返回可播放的音频 URL；可选通过 SignalR 推送到用户设备（需 X-User-Id 请求头）。提供方与输出格式由服务端配置决定。")]
    public async Task<TtsToolResponse> TextToSpeech(
        [Description("要朗读的文本（超长会按配置截断）")] string text,
        [Description("音色：DeepSeek 为 stella/tide；Azure 为 zh-CN-XiaoxiaoNeural 等。留空使用服务端默认值")] string? voice = null,
        [Description("输出格式：wav / mp3 / ogg。留空使用服务端配置（默认 ogg）")] string? format = null,
        [Description("是否推送音频到该用户的所有设备（需要 X-User-Id 请求头）")] bool pushToDevice = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation(
                "收到 TTS 请求 - 文本长度: {Length}, voice: {Voice}, format: {Format}, push: {Push}",
                text?.Length ?? 0, voice ?? "默认", format ?? "默认", pushToDevice);

            var result = await _ttsService.SynthesizeAsync(text ?? string.Empty, voice, format, cancellationToken);
            if (!result.Success || result.Audio is null)
            {
                return new TtsToolResponse
                {
                    Success = false,
                    Provider = _ttsService.ProviderName,
                    Message = result.ErrorMessage ?? "语音合成失败"
                };
            }

            var stored = await _audioStorageService.SaveAudioAsync(
                result.Audio,
                result.Format,
                Guid.NewGuid(),
                cancellationToken);

            var response = new TtsToolResponse
            {
                Success = true,
                Provider = result.Provider,
                Format = result.Format,
                Url = stored.Url,
                FileName = stored.FileName,
                SizeBytes = stored.Size,
                Transcoded = result.Transcoded,
                Message = "语音合成成功"
            };

            if (pushToDevice)
            {
                var userId = _httpContextAccessor.HttpContext?.Request.Headers["X-User-Id"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(userId))
                {
                    response.Message = "语音合成成功，但缺少 X-User-Id 请求头，未推送到设备";
                    return response;
                }

                var payload = new
                {
                    action = "audio",
                    url = stored.Url,
                    title = text is { Length: > 30 } ? text[..30] + "…" : text
                };
                await _devicePushService.SendCustomMessageAsync(userId, payload, cancellationToken);
                response.Pushed = true;
                response.Message = "语音合成成功并已推送到设备";
                _logger.LogInformation("TTS 音频已推送到用户 {UserId}: {Url}", userId, stored.Url);
            }

            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TTS 工具处理失败");
            return new TtsToolResponse { Success = false, Message = $"语音合成失败: {ex.Message}" };
        }
    }
}

/// <summary>
/// TTS 工具响应
/// </summary>
public class TtsToolResponse
{
    public bool Success { get; set; }

    public string? Message { get; set; }

    public string? Provider { get; set; }

    public string? Format { get; set; }

    public string? Url { get; set; }

    public string? FileName { get; set; }

    public long SizeBytes { get; set; }

    public bool Transcoded { get; set; }

    public bool Pushed { get; set; }
}
