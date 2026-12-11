# generated-audio

该目录用于存放运行时生成的音频文件（例如 `text_to_speech` 工具合成的语音）。

- 目录由 `AudioStorage:StoragePath`（默认 `generated-audio`）决定，服务启动/首次写入时自动创建
- 访问 URL 前缀由 `AudioStorage:BaseUrl` 决定
- 过期清理受 `AudioStorage:EnableAutoCleanup` / `RetentionDays` 控制
- 本目录下的生成文件已在 [.gitignore](./.gitignore) 中忽略，不要提交
