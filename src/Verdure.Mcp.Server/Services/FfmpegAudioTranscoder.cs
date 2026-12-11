using System.Diagnostics;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Server.Settings;

namespace Verdure.Mcp.Server.Services;

/// <summary>
/// 音频格式转换。TTS 提供方只输出原生格式（DeepSeek=wav，Azure=mp3），
/// 设备端/统一存储需要 ogg 时由这里用 ffmpeg 转码。
/// </summary>
public interface IAudioTranscoder
{
    Task<TtsSynthesisResult> ConvertAsync(
        byte[] audio,
        string sourceFormat,
        string targetFormat,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 基于 ffmpeg 的转码实现（stdin → stdout，不落临时文件）。
/// ffmpeg 不存在或转码失败时降级返回原始音频，避免整条语音链路失败。
/// </summary>
public class FfmpegAudioTranscoder : IAudioTranscoder
{
    private readonly TtsSettings _settings;
    private readonly ILogger<FfmpegAudioTranscoder> _logger;

    public FfmpegAudioTranscoder(IOptions<TtsSettings> settings, ILogger<FfmpegAudioTranscoder> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<TtsSynthesisResult> ConvertAsync(
        byte[] audio,
        string sourceFormat,
        string targetFormat,
        CancellationToken cancellationToken = default)
    {
        var target = AudioFormats.Normalize(targetFormat);
        if (target is null || target == sourceFormat)
        {
            return TtsSynthesisResult.Ok(audio, sourceFormat);
        }

        var args = BuildArguments(target);
        if (args is null)
        {
            return TtsSynthesisResult.Ok(audio, sourceFormat);
        }

        try
        {
            var converted = await RunFfmpegAsync(args, audio, cancellationToken);
            _logger.LogInformation(
                "音频转码完成 - {Source} -> {Target}, {FromBytes}B -> {ToBytes}B",
                sourceFormat, target, audio.Length, converted.Length);
            return TtsSynthesisResult.Ok(converted, target);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ffmpeg 转码失败（{Source} -> {Target}），返回原始音频", sourceFormat, target);
            return TtsSynthesisResult.Ok(audio, sourceFormat);
        }
    }

    /// <summary>
    /// ogg 用 libopus 48kHz 单声道，和 wwwroot/audios 里现有音频保持一致（设备已验证可播）
    /// </summary>
    private static string[]? BuildArguments(string target) => target switch
    {
        "ogg" =>
        [
            "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
            "-vn", "-ac", "1", "-ar", "48000", "-c:a", "libopus", "-b:a", "48k",
            "-f", "ogg", "pipe:1"
        ],
        "mp3" =>
        [
            "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
            "-vn", "-ac", "1", "-ar", "24000", "-c:a", "libmp3lame", "-b:a", "48k",
            "-f", "mp3", "pipe:1"
        ],
        "wav" =>
        [
            "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
            "-vn", "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le",
            "-f", "wav", "pipe:1"
        ],
        _ => null
    };

    private async Task<byte[]> RunFfmpegAsync(string[] args, byte[] input, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _settings.FfmpegPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 ffmpeg 进程");

        await using var stdout = process.StandardOutput.BaseStream;
        using var outputBuffer = new MemoryStream();
        var copyTask = stdout.CopyToAsync(outputBuffer, cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
            process.StandardInput.Close();

            await copyTask;
            await process.WaitForExitAsync(cancellationToken);
            var error = await errorTask;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"ffmpeg 退出码 {process.ExitCode}: {error.Trim()}");
            }

            return outputBuffer.ToArray();
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 进程已退出，忽略
            }

            throw;
        }
    }
}
