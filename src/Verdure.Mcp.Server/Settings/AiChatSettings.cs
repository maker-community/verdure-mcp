namespace Verdure.Mcp.Server.Settings;

/// <summary>
/// AI 对话配置。默认走 DeepSeek 的 Responses API（OpenAI 兼容协议）
/// </summary>
public class AiChatSettings
{
    public const string SectionName = "AiChat";

    /// <summary>
    /// 对话提供方：DeepSeek 或 None（None 时聊天使用内置模板回复）
    /// </summary>
    public string Provider { get; set; } = "DeepSeek";

    public DeepSeekChatSettings DeepSeek { get; set; } = new();
}

/// <summary>
/// DeepSeek 对话配置（Responses API，base_url 为 https://api.deepseek.com）
/// </summary>
public class DeepSeekChatSettings
{
    /// <summary>
    /// DeepSeek 网关。也可用 https://api.deepseek.com/v1
    /// </summary>
    public string Endpoint { get; set; } = "https://api.deepseek.com";

    /// <summary>
    /// DeepSeek API Key（本地调试写 appsettings.Local.json，生产环境用 AiChat__DeepSeek__ApiKey）
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 模型：deepseek-flash（支持图片输入）/ deepseek-v4-pro（支持 web_search、思考模式）
    /// </summary>
    public string Model { get; set; } = "deepseek-flash";

    /// <summary>
    /// 采样温度，DeepSeek 取值范围 [0.0, 2.0]
    /// </summary>
    public float Temperature { get; set; } = 1.0f;

    /// <summary>
    /// 最大输出 token 数（思考模式下 reasoning 也占预算，建议不低于 2048）
    /// </summary>
    public int MaxOutputTokens { get; set; } = 2048;

    /// <summary>
    /// 推理强度：none（默认关闭思考，响应快、便宜）/ low / medium / high
    /// </summary>
    public string ReasoningEffort { get; set; } = "none";

    /// <summary>
    /// 单次对话超时时间（秒）
    /// </summary>
    public int TimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// 带入的历史消息条数（越大越连贯，但更费 token）
    /// </summary>
    public int HistoryMessageCount { get; set; } = 10;
}
