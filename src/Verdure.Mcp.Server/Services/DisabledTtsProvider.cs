namespace Verdure.Mcp.Server.Services;

/// <summary>
/// Tts:Provider=None 时使用的占位实现，保证 MCP 工具仍可构造并给出明确提示
/// </summary>
public class DisabledTtsProvider : ITtsProvider
{
    public string Name => "None";

    public string NativeFormat => "wav";

    public Task<TtsSynthesisResult> SynthesizeAsync(
        string text,
        TtsSynthesisOptions options,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(TtsSynthesisResult.Fail("TTS 未启用（Tts:Provider=None）"));
}
