namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 单次语音合成参数
/// </summary>
public sealed class TtsSynthesisOptions
{
    /// <summary>
    /// 期望的输出格式（wav/mp3/ogg），提供方不一定支持，未支持时由 <see cref="ITtsService"/> 负责转码
    /// </summary>
    public string Format { get; init; } = "wav";

    /// <summary>
    /// 音色（DeepSeek: stella/tide；Azure: zh-CN-XiaoxiaoNeural 等）。为空时使用配置默认值
    /// </summary>
    public string? VoiceId { get; init; }
}

/// <summary>
/// 语音合成原始结果（提供方原生格式）
/// </summary>
public sealed class TtsSynthesisResult
{
    public bool Success { get; init; }

    public byte[]? Audio { get; init; }

    /// <summary>
    /// 实际音频格式：wav / mp3 / ogg / pcm
    /// </summary>
    public string Format { get; init; } = "wav";

    public string? ContentType { get; init; }

    public string? ErrorMessage { get; init; }

    public static TtsSynthesisResult Ok(byte[] audio, string format) =>
        new() { Success = true, Audio = audio, Format = format, ContentType = AudioFormats.GetContentType(format) };

    public static TtsSynthesisResult Fail(string message) => new() { Success = false, ErrorMessage = message };
}

/// <summary>
/// 音频格式工具
/// </summary>
public static class AudioFormats
{
    public static readonly string[] Supported = ["wav", "mp3", "ogg"];

    public static string? Normalize(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return null;
        }

        var value = format.Trim().TrimStart('.').ToLowerInvariant();
        return value switch
        {
            "wav" or "wave" => "wav",
            "mp3" => "mp3",
            "ogg" or "oga" or "opus" => "ogg",
            _ => null
        };
    }

    public static string GetContentType(string format) => format switch
    {
        "wav" => "audio/wav",
        "mp3" => "audio/mpeg",
        "ogg" => "audio/ogg",
        "pcm" => "audio/pcm",
        _ => "application/octet-stream"
    };
}

/// <summary>
/// 语音合成提供方（DeepSeek / Azure Speech ...），新增提供方只需实现本接口并在 Program 中按配置注册
/// </summary>
public interface ITtsProvider
{
    /// <summary>
    /// 提供方名称，用于日志与响应
    /// </summary>
    string Name { get; }

    /// <summary>
    /// 原生输出格式（不做转码时的格式）
    /// </summary>
    string NativeFormat { get; }

    Task<TtsSynthesisResult> SynthesizeAsync(
        string text,
        TtsSynthesisOptions options,
        CancellationToken cancellationToken = default);
}
