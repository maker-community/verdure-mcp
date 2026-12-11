namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 生成音频存储服务接口
/// </summary>
public interface IAudioStorageService
{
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

    public required string FileName { get; init; }

    public long Size { get; init; }
}
