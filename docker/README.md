# Docker 部署指南

## 📦 构建镜像

使用 Alpine Linux 基础镜像，优化后的镜像大小约 **230MB**（相比 Debian 版本节省约 100MB）。

### 基本构建命令

```powershell
# 从项目根目录构建
docker build -f docker/Dockerfile -t gilzhang/verdure-mcp-server:v1.2.0 .
```

### 使用构建参数

```powershell
# 指定构建配置（默认为 Release）
docker build -f docker/Dockerfile --build-arg BUILD_CONFIGURATION=Release -t gilzhang/verdure-mcp-server:v1.2.0 .
```

## 从 v1.1.0 切换到 v1.2.0

1. 备份数据库和配置，保留旧镜像与媒体卷。核对数据库普通连接余量，扣除超级用户保留槽及其他服务高峰用量。不要让两个版本同时消费同一 Hangfire 队列。
2. 沿用服务端 /app/appsettings.json 只读挂载，移除 /app/wwwroot/appsettings.json。保留 /app/wwwroot/audios、/app/wwwroot/generated-audio、/app/wwwroot/generated-images 的可写挂载。持久化 Data Protection 密钥并限制访问。
3. 在已有 DefaultConnection 中设置 Maximum Pool Size=8、Minimum Pool Size=0、Connection Idle Lifetime=120，作为小型共享库的初始值。设置 Hangfire__WorkerCount=2。池上限按池计算，需要核对实际总连接数。保护连接字符串，不要提交或打印。
4. 保留原域名与反向代理网络。设置 Website__KnownProxy 为应用实际看到的可信代理 IP，并确认代理覆盖 Host 和 X-Forwarded-Proto。移除 WASM 缓存规则，保留服务端 Cache-Control。核对登录与退出回调及 JWT 受众，参见[升级指南](../docs/StaticSSR.md)。
5. 确认队列无待处理任务，停止旧主实例后启动新镜像。核对 /health 和 /api/version、登录退出、服务列表、管理员 /hangfire/ 心跳和连接数。若失败，先停新实例，再恢复旧镜像、配置及旧静态配置挂载。切勿直接清空 Hangfire 表。

## 🚀 运行容器

### 基本运行

```powershell
docker run -d `
  --name verdure-mcp-server `
  -p 8080:8080 `
  -e ConnectionStrings__DefaultConnection="Host=postgres;Database=verdure_mcp;Username=postgres;Password=yourpassword" `
  gilzhang/verdure-mcp-server:v1.2.0
```

### 完整配置示例

```powershell
docker run -d `
  --name verdure-mcp-server `
  -p 8080:8080 `
  -e ASPNETCORE_ENVIRONMENT=Production `
  -e ConnectionStrings__DefaultConnection="Host=postgres;Database=verdure_mcp;Username=postgres;Password=yourpassword" `
  -e AzureOpenAI__Endpoint="https://your-openai.openai.azure.com/" `
  -e AzureOpenAI__ApiKey="your-api-key" `
  -e Email__SmtpHost="smtp.gmail.com" `
  -e Email__SmtpPort=587 `
  gilzhang/verdure-mcp-server:v1.2.0
```

## 🔧 配置文件挂载

先将 MCP_NGINX_IP 设置为同一 Docker 网络内 Nginx 的实际固定地址。容器重建时复用 verdure-mcp-server-keys，勿与其他站点共享。密钥卷默认未加密，限制宿主机访问并使用受保护的备份。

### Nginx 切换

保留现有 TLS、域名、安全响应头、Docker DNS、WebSocket 和超时设置。仅在工具桥 HTTPS server 中移除旧的 Cache-Control 覆盖、proxy_hide_header Cache-Control 和 proxy_hide_header Expires，移除旧版 index.html、service-worker.js、_framework 及静态扩展名专用 location。保留 /health 和通用 location /，在通用 location 中设置 proxy_cache off 和 proxy_buffering off。沿用 http 层的 Host 和 X-Forwarded-Proto 转发，避免在 location 中单独重设部分 proxy_set_header 导致其他头失去继承。检查 nginx -t 后再重载，确认登录回调为 HTTPS、首页返回 private, no-store、设备连接可用。回退时恢复原站点配置。

可以通过挂载配置文件到 `/app/appsettings.json` 来覆盖默认设置：

```powershell
docker run -d `
  --name verdure-mcp-server `
  -p 8080:8080 `
  -e KeysDirectory=/data/keys `
  -e Website__KnownProxy="$env:MCP_NGINX_IP" `
  -v verdure-mcp-server-keys:/data/keys `
  -v ${PWD}/config/appsettings.json:/app/appsettings.json:ro `
  gilzhang/verdure-mcp-server:v1.2.0
```

站点使用服务端配置，禁止向 wwwroot 挂载密钥。参见[升级指南](../docs/StaticSSR.md)。

## 📊 健康检查

容器内置健康检查，每 30 秒检查一次 `/health` 端点：

```powershell
# 查看容器健康状态
docker inspect --format='{{.State.Health.Status}}' verdure-mcp-server
```

健康检查配置：
- 检查间隔：30 秒
- 超时时间：10 秒
- 启动等待：40 秒
- 重试次数：3 次

## 🌐 访问应用

容器启动后，通过以下地址访问：

- **Web 界面**：http://localhost:8080
- **API 文档**：http://localhost:8080/scalar/v1（开发环境）
- **健康检查**：http://localhost:8080/health
- **版本信息**：http://localhost:8080/api/version

## 🐛 调试

### 查看日志

```powershell
# 查看容器日志
docker logs verdure-mcp-server

# 实时跟踪日志
docker logs -f verdure-mcp-server
```

### 进入容器

```powershell
# 以 shell 方式进入容器
docker exec -it verdure-mcp-server /bin/sh
```

### 检查文件

```powershell
# 检查 Blazor 静态文件
docker exec verdure-mcp-server ls -la /app/wwwroot/_content/Verdure.Mcp.Web

# 检查服务端配置挂载
docker exec verdure-mcp-server ls -la /app/appsettings.json*
```

## 📝 镜像特性

### Alpine Linux 优化

- **基础镜像**：`mcr.microsoft.com/dotnet/aspnet:11.0-alpine`
- **安全性**：更小的攻击面
- **性能**：轻量级，快速启动

### 包含工具

镜像中包含以下工具：

- `curl`：健康检查
- `icu-libs`：全球化支持
- `tzdata`：时区支持

### 多阶段构建

1. **build** - 使用 .NET SDK 11 编译项目
2. **publish** - 发布应用程序
3. **final** - 运行时镜像（Alpine）

## 🔒 生产环境建议

### 环境变量

建议通过环境变量配置敏感信息，而不是直接写入配置文件：

```powershell
-e ConnectionStrings__DefaultConnection="..." `
-e AzureOpenAI__ApiKey="..." `
-e Email__Password="..."
```

### 资源限制

生产环境中建议设置资源限制：

```powershell
docker run -d `
  --name verdure-mcp-server `
  --memory=512m `
  --cpus=1.0 `
  -p 8080:8080 `
  gilzhang/verdure-mcp-server:v1.2.0
```

### 持久化存储

如果需要持久化数据，建议使用数据卷：

```powershell
docker run -d `
  --name verdure-mcp-server `
  -v verdure-data:/app/data `
  -p 8080:8080 `
  gilzhang/verdure-mcp-server:v1.2.0
```

## 🆘 故障排查

### 问题 1: 前端页面显示空白

**原因**：静态文件未正确包含

**解决**：
```powershell
# 检查构建输出
docker exec verdure-mcp-server ls -la /app/wwwroot/_content/Verdure.Mcp.Web
# 应该包含 site.css 和 copy.js
```

### 问题 2: API 调用失败

**原因**：数据库连接字符串配置错误

**解决**：
```powershell
# 检查环境变量
docker exec verdure-mcp-server sh -c 'test -n "$ConnectionStrings__DefaultConnection"'
```

### 问题 3: 健康检查失败

**原因**：应用启动时间超过 40 秒

**解决**：增加启动等待时间或检查应用日志
```powershell
docker logs verdure-mcp-server
```

## 📚 参考资料

- [Blazor 渲染模式](https://learn.microsoft.com/aspnet/core/blazor/components/render-modes)
- [Docker 最佳实践](https://docs.docker.com/develop/dev-best-practices/)
- [Alpine Linux 包管理](https://wiki.alpinelinux.org/wiki/Alpine_Package_Keeper)
