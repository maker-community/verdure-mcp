using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 生成音频存储实现（与 <see cref="ImageStorageService"/> 保持一致的落盘 + URL 规则）
/// </summary>
public class AudioStorageService : IAudioStorageService
{
    private readonly AudioStorageSettings _settings;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<AudioStorageService> _logger;

    public AudioStorageService(
        IOptions<AudioStorageSettings> settings,
        IWebHostEnvironment environment,
        ILogger<AudioStorageService> logger)
    {
        _settings = settings.Value;
        _environment = environment;
        _logger = logger;
    }

    public Task<AudioStorageResult> SaveOggAsync(
        byte[] audioBytes,
        Guid audioId,
        CancellationToken cancellationToken = default) =>
        SaveAudioAsync(audioBytes, "ogg", audioId, cancellationToken);

    public async Task<AudioStorageResult> SaveAudioAsync(
        byte[] audio,
        string format,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var storagePath = Path.Combine(_environment.WebRootPath ?? _environment.ContentRootPath, _settings.StoragePath);
        if (!Directory.Exists(storagePath))
        {
            Directory.CreateDirectory(storagePath);
            _logger.LogInformation("创建音频存储目录: {StoragePath}", storagePath);
        }

        var fileName = $"{id}.{AudioFormats.Normalize(format) ?? "wav"}";
        var filePath = Path.Combine(storagePath, fileName);
        await File.WriteAllBytesAsync(filePath, audio, cancellationToken);

        var baseUrl = _settings.BaseUrl.TrimEnd('/');
        var url = string.IsNullOrEmpty(baseUrl)
            ? $"/{_settings.StoragePath}/{fileName}"
            : $"{baseUrl}/{_settings.StoragePath}/{fileName}";

        _logger.LogInformation("音频已保存 - {FilePath} ({Size} bytes)", filePath, audio.Length);

        return new AudioStorageResult { Url = url, OggUrl = url, FileName = fileName, Size = audio.Length };
    }

    public Task<int> CleanupExpiredAudioAsync(CancellationToken cancellationToken = default)
    {
        if (!_settings.EnableAutoCleanup)
        {
            return Task.FromResult(0);
        }

        var storagePath = Path.Combine(_environment.WebRootPath ?? _environment.ContentRootPath, _settings.StoragePath);
        if (!Directory.Exists(storagePath))
        {
            return Task.FromResult(0);
        }

        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(_settings.RetentionDays, 1));
        var deleted = 0;

        foreach (var file in Directory.EnumerateFiles(storagePath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (File.GetCreationTimeUtc(file) >= cutoff)
                {
                    continue;
                }

                File.Delete(file);
                deleted++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "清理过期音频失败: {File}", file);
            }
        }

        if (deleted > 0)
        {
            _logger.LogInformation("清理完成，删除了 {Count} 个过期音频", deleted);
        }

        return Task.FromResult(deleted);
    }
}