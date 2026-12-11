# Verdure MCP Server - 优化总结

## 实施的优化

### 1. ✅ 使用 Streamable HTTP 替代 SSE

**改动:**
- 保持了 `WithHttpTransport()` 配置
- MCP C# SDK 默认使用 Streamable HTTP (推荐的新协议)
- 同时支持 SSE 作为后备选项,实现自动检测

**优势:**
- 更现代的协议(2025-06-18 规范)
- 更好的性能和可靠性
- 向后兼容 SSE 客户端

### 2. ✅ 多端点支持 - 不同端点关联不同工具

**实现方式:**

通过 `ConfigureSessionOptions` 回调函数,基于路由参数动态过滤工具:

```csharp
options.ConfigureSessionOptions = async (httpContext, mcpOptions, cancellationToken) =>
{
    var toolCategory = httpContext.Request.RouteValues["toolCategory"]?.ToString()?.ToLower() ?? "all";
    
    switch (toolCategory)
    {
        case "image":
            // 只保留图片生成工具
            break;
        case "email":
            // 只保留邮件工具
            break;
        default:
            // 保留所有工具
            break;
    }
};
```

**路由配置:**

```csharp
app.MapMcp("/{toolCategory?}");
```

### 3. ✅ 新增邮件工具

**创建的文件:**
- `src/Verdure.Mcp.Server/Tools/EmailTool.cs`

**功能:**
- 发送邮件
- 支持 HTML 格式邮件正文
- 支持 base64 图片附件
- 安全的 HTML 编码防止 XSS

### 4. ✅ 完善文档

**更新的文档:**
- `README.md` - 更新端点说明、工具列表和客户端配置
- `TESTING.md` - 新建测试指南,包含详细的测试步骤

## 可用的端点

| 端点 | 工具 | 用途 |
|------|------|------|
| `/` 或 `/all` | 所有工具 | 同时使用图片和邮件功能 |
| `/image` | 图片生成工具 | 只需要图片生成功能 |
| `/email` | 邮件工具 | 只需要邮件发送功能 |

## 工具列表

### 图片端点 (`/image`)
1. `generate_image` - 生成图片
2. `get_image_task_status` - 查询生成任务状态

### 邮件端点 (`/email`)
1. `send_email` - 发送邮件(支持附件)

### 所有工具端点 (`/all`)
包含上述所有工具

## 客户端配置示例

### Claude Desktop

```json
{
  "mcpServers": {
    "verdure-all": {
      "transport": {
        "type": "http",
        "url": "http://localhost:5000/all",
        "headers": {
          "Authorization": "Bearer YOUR_TOKEN"
        }
      }
    },
    "verdure-image": {
      "transport": {
        "type": "http",
        "url": "http://localhost:5000/image",
        "headers": {
          "Authorization": "Bearer YOUR_TOKEN"
        }
      }
    }
  }
}
```

## 架构优势

### 1. 灵活性
- 可以为不同的用例配置不同的端点
- 客户端可以选择只连接需要的工具集

### 2. 安全性
- 可以对不同端点应用不同的权限策略
- 减少暴露的攻击面

### 3. 性能
- 客户端只加载需要的工具
- 减少不必要的工具列表传输

### 4. 可扩展性
- 易于添加新的工具类别
- 只需在 switch 语句中添加新的 case

## 下一步建议

### 可选的进一步优化:

1. **基于权限的工具过滤**
   ```csharp
   var userRoles = httpContext.User.Claims
       .Where(c => c.Type == ClaimTypes.Role)
       .Select(c => c.Value);
   
   // 根据角色过滤工具
   ```

2. **每个端点的速率限制**
   ```csharp
   options.ConfigureSessionOptions = async (httpContext, mcpOptions, ct) =>
   {
       var category = httpContext.Request.RouteValues["toolCategory"];
       
       // 为图片端点设置更严格的限制
       if (category == "image")
       {
           // 应用特定的速率限制
       }
   };
   ```

3. **工具使用统计**
   - 记录每个端点的使用频率
   - 分析哪些工具最常用

4. **动态工具注册**
   - 从配置文件读取工具分类
   - 支持运行时添加/删除工具类别

## 测试验证

运行以下命令验证优化:

```bash
# 1. 启动服务器
dotnet run --project src/Verdure.Mcp.Server

# 2. 创建测试 token
curl -X POST "http://localhost:5000/admin/tokens?name=test"

# 3. 测试不同端点
curl -X POST http://localhost:5000/all \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'
```

详细测试步骤请参考 `TESTING.md`。

## 技术细节

### 使用的 MCP SDK 功能

1. **HttpServerTransportOptions.ConfigureSessionOptions**
   - 每个会话启动时调用
   - 可访问 HttpContext 进行路由判断
   - 可修改 McpServerOptions 来过滤工具

2. **ToolCollection**
   - 动态的工具集合
   - 支持运行时添加/删除工具
   - 自动同步到客户端

3. **Streamable HTTP Transport**
   - 新协议支持
   - 更好的性能
   - 自动降级到 SSE

## 文件变更清单

### 新增文件
- ✅ `src/Verdure.Mcp.Server/Tools/EmailTool.cs`
- ✅ `TESTING.md`
- ✅ `OPTIMIZATION_SUMMARY.md` (本文件)

### 修改文件
- ✅ `src/Verdure.Mcp.Server/Program.cs`
- ✅ `README.md`

### 核心改动
1. 添加路由参数支持: `app.MapMcp("/{toolCategory?}")`
2. 实现工具过滤逻辑
3. 注册新的 EmailTool
4. 更新文档说明

## 总结

本次优化成功实现了:
- ✅ 使用现代的 Streamable HTTP 协议
- ✅ 多端点支持,灵活的工具分组
- ✅ 新增邮件发送功能
- ✅ 完善的文档和测试指南
- ✅ 保持向后兼容性

项目现在具备了更好的灵活性、可扩展性和用户体验!

---

# Blazor WASM 首屏加载优化 (2026-12)

参考 `verdure-mcp-for-xiaozhi` 的首屏体积优化（ICU 子集 / 图片压缩 / 移除 Google Fonts），
结合本项目由 Kestrel 直接托管 WASM 静态资源（没有 Nginx）的现状，做了一轮首屏优化。

## 改动清单

| 位置 | 改动 | 效果（实测） |
|------|------|--------------|
| [Verdure.Mcp.Web.csproj](../src/Verdure.Mcp.Web/Verdure.Mcp.Web.csproj) | 增加 `BlazorIcuDataFileName=icudt_CJK.dat` | 只发布 CJK 子集，不再打包 `icudt_no_CJK` / `icudt_EFIGS`（部署体积 −1.6MB，brotli 后 −470KB） |
| [Program.cs](../src/Verdure.Mcp.Server/Program.cs) | 新增 `AddResponseCompression`（Brotli → Gzip）+ `UseResponseCompression()` | 此前 wwwroot / `_content` 资源完全未压缩 |
| [Program.cs](../src/Verdure.Mcp.Server/Program.cs) | `UseStaticFiles` / `MapFallbackToFile` 增加缓存头 | 静态资源 `max-age=86400`；`index.html`、`appsettings.json` 保持 `no-cache` |
| [index.html](../src/Verdure.Mcp.Web/wwwroot/index.html) | 移除 Google Fonts 外链 | 去掉一个跨域 render-blocking 请求（弱网下 DNS+TLS 常常数秒） |
| [app.css](../src/Verdure.Mcp.Web/wwwroot/css/app.css) | 字体栈改为系统字体 | 中英文都有回退，不再依赖外链字体 |
| `wwwroot/alipay.JPG` / `wechat.JPG` | 752×752 / 676×676 → 512×512，quality 90，4:4:4 | 152KB→51KB、146KB→49KB（页面按 240×240 展示，二维码仍清晰） |

## 首屏传输实测（首页，zh-CN，br）

| 资源 | 优化前 | 优化后 |
|------|--------|--------|
| index.html | 5.0 KB | 2.4 KB |
| googleapis 字体样式表 | 跨域请求（阻塞渲染） | 无 |
| `_content/MudBlazor/MudBlazor.min.css` | 610.9 KB | 98.7 KB |
| `_content/MudBlazor/MudBlazor.min.js` | 75.4 KB | 22.3 KB |
| `AuthenticationService.js` | 292.4 KB | 98.3 KB |
| `css/app.css` | 5.9 KB | 2.1 KB |
| **静态资源合计** | **≈ 990 KB** | **≈ 224 KB** |

`_framework/*` 由 `UseBlazorFrameworkFiles` 直接返回 SDK 生成的 `.br/.gz`，
压缩中间件检测到已有 `Content-Encoding` 会自动跳过，不会重复压缩；该目录仍保持 `no-cache`（ETag 条件请求）。

## 注意事项

- `wwwroot/generated-images`、`wwwroot/audios` 等**运行时写入/挂载**的目录仍由 `UseStaticFiles` 提供，因此没有改用 `MapStaticAssets()`（后者只识别构建期清单里的资源，运行时新增文件会 404）。
- `appsettings.json` 会在容器启动时被挂载替换（见 `docker/entrypoint.sh`），因此保留 `no-cache`，避免浏览器缓存旧配置。
- 如需进一步压缩体积，可在构建机上安装 `wasm-tools` 工作负载以启用原生链接（可显著减小 `dotnet.native.wasm`），但会明显增加镜像构建时间。

