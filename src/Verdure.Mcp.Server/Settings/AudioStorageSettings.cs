namespace Verdure.Mcp.Server.Settings;

/// <summary>
/// 生成音频（TTS 结果、合成语音）的存储配置
/// </summary>
public class AudioStorageSettings
{
    public const string SectionName = "AudioStorage";

    /// <summary>
    /// 存储目录（相对 wwwroot），默认 generated-audio
    /// </summary>
    public string StoragePath { get; set; } = "generated-audio";

    /// <summary>
    /// 访问基础 URL（域名部分），例如 https://mcp.verdure-hiro.cn
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// 是否启用过期清理
    /// </summary>
    public bool EnableAutoCleanup { get; set; } = true;

    /// <summary>
    /// 保留天数
    /// </summary>
    public int RetentionDays { get; set; } = 1;
}
