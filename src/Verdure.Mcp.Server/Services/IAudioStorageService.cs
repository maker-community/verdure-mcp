namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 生成音频存储服务接口
/// </summary>
public interface IAudioStorageService
{
    /// <summary>
    /// 保存 OGG 音频（Agent 语音合成使用）
    /// </summary>
    Task<AudioStorageResult> SaveOggAsync(byte[] audioBytes, Guid audioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存音频字节到 wwwroot/{AudioStorage:StoragePath}，返回可访问 URL
    /// </summary>
    Task<AudioStorageResult> SaveAudioAsync(
        byte[] audio,
        string format,
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 清理过期音频文件，返回删除数量
    /// </summary>
    Task<int> CleanupExpiredAudioAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 音频存储结果
/// </summary>
public sealed class AudioStorageResult
{
    public required string Url { get; init; }

    /// <summary>
    /// OGG 版本的可访问 URL（Agent 语音合成使用）
    /// </summary>
    public string OggUrl { get; init; } = string.Empty;

    public required string FileName { get; init; }

    public long Size { get; init; }
}
