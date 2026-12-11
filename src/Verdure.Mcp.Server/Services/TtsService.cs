using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 语音合成最终结果（已按配置转码为目标格式）
/// </summary>
public sealed class TtsResult
{
    public bool Success { get; init; }

    public byte[]? Audio { get; init; }

    /// <summary>
    /// 最终音频格式：wav / mp3 / ogg
    /// </summary>
    public string Format { get; init; } = "wav";

    public string ContentType => AudioFormats.GetContentType(Format);

    /// <summary>
    /// 实际使用的提供方（DeepSeek / AzureSpeech / None）
    /// </summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>
    /// 是否发生了转码
    /// </summary>
    public bool Transcoded { get; init; }

    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 语音合成服务：选提供方 → 合成 → 按配置转码（可插拔，提供方由 build 时 DI 注册决定）
/// </summary>
public interface ITtsService
{
    /// <summary>
    /// 当前提供方名称
    /// </summary>
    string ProviderName { get; }

    /// <summary>
    /// 目标输出格式（Tts:OutputFormat）
    /// </summary>
    string OutputFormat { get; }

    Task<TtsResult> SynthesizeAsync(
        string text,
        string? voiceId = null,
        string? format = null,
        CancellationToken cancellationToken = default);
}

public class TtsService : ITtsService
{
    private readonly ITtsProvider _provider;
    private readonly IAudioTranscoder _transcoder;
    private readonly TtsSettings _settings;
    private readonly ILogger<TtsService> _logger;

    public TtsService(
        ITtsProvider provider,
        IAudioTranscoder transcoder,
        IOptions<TtsSettings> settings,
        ILogger<TtsService> logger)
    {
        _provider = provider;
        _transcoder = transcoder;
        _settings = settings.Value;
        _logger = logger;
    }

    public string ProviderName => _provider.Name;

    public string OutputFormat => AudioFormats.Normalize(_settings.OutputFormat) ?? "ogg";

    public async Task<TtsResult> SynthesizeAsync(
        string text,
        string? voiceId = null,
        string? format = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new TtsResult { Success = false, Provider = ProviderName, ErrorMessage = "要朗读的文本不能为空" };
        }

        var maxCharacters = Math.Clamp(_settings.MaxCharacters, 100, 10000);
        var speakText = text.Trim();
        if (speakText.Length > maxCharacters)
        {
            _logger.LogInformation("TTS 文本超长，截断到 {Max} 字符（原始 {Length}）", maxCharacters, speakText.Length);
            speakText = speakText[..maxCharacters];
        }

        var targetFormat = AudioFormats.Normalize(format) ?? OutputFormat;

        var synthesized = await _provider.SynthesizeAsync(
            speakText,
            new TtsSynthesisOptions { Format = targetFormat, VoiceId = voiceId },
            cancellationToken);

        if (!synthesized.Success)
        {
            return new TtsResult
            {
                Success = false,
                Provider = ProviderName,
                Format = targetFormat,
                ErrorMessage = synthesized.ErrorMessage
            };
        }

        var converted = await _transcoder.ConvertAsync(
            synthesized.Audio!,
            synthesized.Format,
            targetFormat,
            cancellationToken);

        if (!converted.Success)
        {
            return new TtsResult
            {
                Success = false,
                Provider = ProviderName,
                Format = synthesized.Format,
                ErrorMessage = converted.ErrorMessage
            };
        }

        return new TtsResult
        {
            Success = true,
            Audio = converted.Audio,
            Format = converted.Format,
            Provider = ProviderName,
            Transcoded = converted.Format != synthesized.Format
        };
    }
}
