namespace Verdure.Mcp.Server.Settings;

/// <summary>
/// 生图服务提供方配置
/// </summary>
public class ImageGenerationSettings
{
    public const string SectionName = "ImageGeneration";

    /// <summary>
    /// 生图提供方：Alibaba（阿里云百炼/通义万相，默认）或 Azure（Azure OpenAI DALL-E）
    /// </summary>
    public string Provider { get; set; } = "Alibaba";

    public AlibabaImageSettings Alibaba { get; set; } = new();
}

/// <summary>
/// 阿里云百炼（DashScope / 通义万相）文生图配置
/// </summary>
public class AlibabaImageSettings
{
    /// <summary>
    /// 百炼 API Key（生产环境用环境变量 ImageGeneration__Alibaba__ApiKey 注入）
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 百炼地域网关。北京地域：https://dashscope.aliyuncs.com
    /// </summary>
    public string BaseUrl { get; set; } = "https://dashscope.aliyuncs.com";

    /// <summary>
    /// 文生图模型，例如 wan2.2-t2i-flash / wan2.2-t2i-plus
    /// </summary>
    public string Model { get; set; } = "wan2.2-t2i-flash";

    /// <summary>
    /// 反向提示词（可选）
    /// </summary>
    public string? NegativePrompt { get; set; }

    /// <summary>
    /// 是否开启提示词自动改写
    /// </summary>
    public bool PromptExtend { get; set; } = true;

    /// <summary>
    /// 是否添加水印
    /// </summary>
    public bool Watermark { get; set; }

    /// <summary>
    /// 异步任务最长等待时间（秒）
    /// </summary>
    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// 任务状态轮询间隔（秒）
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 3;
}
