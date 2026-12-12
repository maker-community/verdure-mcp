namespace Verdure.Mcp.Server.Settings;

/// <summary>
/// 语音合成（TTS）配置。提供方可在 DeepSeek / AzureSpeech 之间切换，输出格式可配置。
/// </summary>
public class TtsSettings
{
    public const string SectionName = "Tts";

    /// <summary>
    /// 提供方：DeepSeek（默认，官方 /v1/tools/tts）、AzureSpeech、None（调用时返回未配置错误）
    /// </summary>
    public string Provider { get; set; } = "DeepSeek";

    /// <summary>
    /// 目标输出格式：ogg（默认，与 wwwroot/audios 现有 Opus/48kHz 一致）/ mp3 / wav
    /// </summary>
    public string OutputFormat { get; set; } = "ogg";

    /// <summary>
    /// ffmpeg 可执行文件路径。容器内为 ffmpeg；本地调试可填绝对路径（如 D:\ffmpeg\bin\ffmpeg.exe）
    /// </summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>
    /// 单次合成的最大字符数（DeepSeek 计费按「汉字=2 字符」，上限 10000 计费字符）
    /// </summary>
    public int MaxCharacters { get; set; } = 4500;

    /// <summary>
    /// 是否让 Agent 群聊回复自动合成语音（默认 true）。
    /// 语音按字符计费且每条回复都会触发，成本敏感时置 false，只保留 text_to_speech 工具按需合成
    /// </summary>
    public bool AgentVoiceEnabled { get; set; } = true;

    /// <summary>
    /// Agent 自动语音的长度上限（字符）。超过则跳过自动合成，避免长回复一次消耗大量 TTS 额度
    /// </summary>
    public int AgentVoiceMaxCharacters { get; set; } = 300;

    public DeepSeekTtsSettings DeepSeek { get; set; } = new();

    public AzureSpeechTtsSettings AzureSpeech { get; set; } = new();
}

/// <summary>
/// DeepSeek 官方 TTS（POST /v1/tools/tts，整段合成，返回音频流）
/// </summary>
public class DeepSeekTtsSettings
{
    /// <summary>
    /// DeepSeek 网关，默认 https://api.deepseek.com
    /// </summary>
    public string Endpoint { get; set; } = "https://api.deepseek.com";

    /// <summary>
    /// 留空时复用 AiChat:DeepSeek:ApiKey
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 音色：stella（海星，女声，默认）/ tide（暗潮，男声）
    /// </summary>
    public string VoiceId { get; set; } = "stella";

    /// <summary>
    /// 朗读前是否去掉 Markdown 格式
    /// </summary>
    public bool FilterMarkdown { get; set; } = true;

    /// <summary>
    /// 请求超时（秒）
    /// </summary>
    public int TimeoutSeconds { get; set; } = 120;
}

/// <summary>
/// Azure 语音合成（REST 接口，避免 Cognitive Services SDK 在 Alpine/musl 上的原生依赖问题）
/// </summary>
public class AzureSpeechTtsSettings
{
    public string SubscriptionKey { get; set; } = string.Empty;

    /// <summary>
    /// 区域，例如 eastus / eastasia
    /// </summary>
    public string Region { get; set; } = "eastus";

    /// <summary>
    /// 发音人，例如 zh-CN-XiaoxiaoNeural
    /// </summary>
    public string VoiceName { get; set; } = "zh-CN-XiaoxiaoNeural";

    /// <summary>
    /// SSML 语言，例如 zh-CN
    /// </summary>
    public string Language { get; set; } = "zh-CN";

    /// <summary>
    /// Azure 输出格式（原生能力），默认 mp3
    /// </summary>
    public string OutputFormat { get; set; } = "audio-24khz-48kbitrate-mono-mp3";

    public int TimeoutSeconds { get; set; } = 120;
}
