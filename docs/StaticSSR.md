# Verdure MCP 网站迁移与验证

[中文首页](../README.md) · [Web 组件](../src/Verdure.Mcp.Web/) · [登录与写操作](../src/Verdure.Mcp.Server/Extensions/Website.cs)

## 运行方式

使用 .NET 11 SDK 在仓库根目录执行以下命令。本地启动应用前先配置独立 PostgreSQL 数据库和 Keycloak。服务启动时会自动执行迁移并启动 PostgreSQL 后台任务消费者，开发时不要指向生产数据库。

```powershell
dotnet restore Verdure.Mcp.slnx --source https://api.nuget.org/v3/index.json
dotnet build Verdure.Mcp.slnx -c Release --no-restore -p:RestoreSources=https://api.nuget.org/v3/index.json
dotnet run --project src/Verdure.Mcp.Server
```

Web 是 Razor 组件库，由 Server 承载。目录、详情和管理页复用同一套业务服务，表单由服务器处理。中文站名为绿荫工具桥，英文沿用 Verdure MCP。首页、顶部导航、页脚和浏览器图标共用[桥形标志](../src/Verdure.Mcp.Web/wwwroot/brand/mark.svg)。语言与外观菜单、明暗主题与创客驿站保持一致。首页依据屏幕宽度选取 bridge-wide.webp 或 bridge-mobile.webp，保留中央文字区域。复制地址和令牌的脚本只在对应页面加载。设备 SignalR 仍使用 /hub/device，普通网页无需维持 Blazor 连接。

## 同一品牌下的两套页面布局

[首页布局](../src/Verdure.Mcp.Web/Layout/LandingLayout.razor) 使用全宽介绍区、核心功能、技术架构、社区与四步接入。页面通过 @layout 选择布局。导航锚点与区块 ID 成对维护。登录后主按钮直接进入 MCP 广场。

[控制台布局](../src/Verdure.Mcp.Web/Layout/MainLayout.razor) 默认用于业务页面。[侧栏](../src/Verdure.Mcp.Web/Layout/Sidebar.razor) 按账号权限分组，窄屏默认收起。服务详情采用主次两栏，个人中心使用等宽两栏，密钥和管理数据在桌面使用表格，在窄屏以字段标签分组。服务端权限策略独立于菜单显示。

[顶部工具](../src/Verdure.Mcp.Web/Layout/Topbar.razor)、[页脚](../src/Verdure.Mcp.Web/Layout/SiteFooter.razor) 和[样式变量](../src/Verdure.Mcp.Web/wwwroot/site.css) 由两套布局共享。新增布局时使用独立根类限定规则，避免改动全局颜色、主题和导航行为。回归测试检查首页区块顺序、登录按钮目标、侧栏开合以及控制台宽度。

[支持页](../src/Verdure.Mcp.Web/Pages/Support.razor) 独立加载 [support.js](../src/Verdure.Mcp.Web/wwwroot/support.js)。原生 dialog 仅在用户打开时加载对应收款码，微信与支付宝在同一弹窗内切换。自动化检查图片可用性、关闭与焦点恢复，不发起真实支付。

## 访问边界

首页、支持页、登录入口、版本与健康检查对游客开放。首页不列出广场，已登录用户通过「进入控制台」访问。广场、服务详情、个人中心、退出确认和密钥管理均要求登录。服务与用户管理还要通过 AdminPolicy，菜单显隐仅方便导航。

**客户端兼容性**　原先可匿名读取的 `/api/mcp-services` 列表、分页、分类和详情现要求 Keycloak 签发的有效 JWT Bearer。客户端需在升级前完成迁移。网页 Cookie 和 MCP 工具令牌不能替代此 JWT。普通账号无法查看已停用服务的详情。开发环境下的令牌签发和设备调试接口也要求管理员身份。

自动化在临时 Realm 中为测试账号启用直接授权，以独立验证 JWT 和 Cookie 的边界。生产网页仍使用授权码与 PKCE，不需要开启直接授权。

## 从 WASM 部署升级

1. 移除旧的 wwwroot/appsettings.json 挂载和前端缓存规则。将设置注入服务进程。数据库使用 `ConnectionStrings__DefaultConnection`。先备份并在预发布环境验证旧数据与迁移。不要把真实密钥放入仓库。
2. 设置 `Keycloak__Authority`（不含 realms 路径）、`Keycloak__Realm`、`Keycloak__ClientId`、`Keycloak__Audience`。启用授权码与 PKCE，访问令牌需包含预期受众。机密客户端通过 Secret 传入 `Keycloak__ClientSecret`。只允许本机测试使用 HTTP。
3. 在 Keycloak 精确登记站点的 /authentication/login-callback 和 /authentication/logout-callback，分别作为登录和退出回调。HTTPS 在代理终止时，通过 `Website__KnownProxy` 指定直连代理 IP，代理保留公开 Host 并覆盖 X-Forwarded-Proto。限制 AllowedHosts。多副本或滚动部署应共享并持久化受保护的 ASP.NET Core Data Protection 密钥。
4. 浏览器使用独立 Cookie，登录票据最多 15 分钟且不超过访问令牌有效期。仅保留退出需要的 ID Token 和必要声明。外部 API 保留 JWT，MCP 端点保留 API Token。迁移后需重新登录。权限变更后应考虑已有 Cookie 的剩余有效期。
5. 检查 /health、目录、登录、退出、服务管理及令牌撤销。原有用户管理页仍提示通过 Keycloak 管理。回退时恢复旧应用镜像及其公开客户端配置，禁止将服务端配置挂到静态目录。

## 自动化验证

安装 Python Playwright、Edge 和 Docker，完成以上还原后运行以下命令。测试会发布临时 Release 副本，使用两个临时容器和随机本机端口，不需要启动生产服务。截图开关记录首页、支持页和隔离测试账号的控制台布局，避免保存支付码或访问令牌。

```powershell
python -m pip install playwright
python -X utf8 tests/website.py --screenshots "$env:TEMP/verdure-mcp-screens"
```

[集成测试](../tests/website.py) 创建临时 Keycloak Realm、普通用户和管理员。验证三种宽度、语言切换、无脚本访问、OIDC 登录退出、表单防伪、受限路由、服务增删改、API 认证隔离以及创建令牌后调用 MCP initialize 并撤销。测试不调用付费模型、不连接实体设备、不发送邮件。

[弱网测试](../tests/cold_start.py) 也可单独运行。传入已启动的本机根地址，原版发布站点加 `--baseline`。Edge 新浏览器上下文禁止外部请求，CDP 设置下载 128000 B/s、上传 64000 B/s、延迟 150 ms。从导航开始计时，直到包含 Verdure MCP 的主标题可见。网络空闲后统计已完成请求及 encodedDataLength。新版阈值为标题 4 秒内、总量小于 150000 字节、无 WASM 和框架启动请求。

本地对照使用提交 4c96496 的 .NET 10 Web Release 静态发布文件，按浏览器请求提供 Brotli 版本。新版使用 .NET 11 Server Release、临时 PostgreSQL 和 Keycloak。原版测得 30.531 秒、77 个请求、3505671 字节。纯文字与内联图形版测得 0.312 秒、2 个请求、4321 字节。加入系列站点封面和图标后，恢复旧版首页结构后一次桌面测量为 0.312 秒、5 个请求、60217 字节。更新品牌和导航后测得 0.406 秒、5 个请求、62063 字节。更换独立网络主题封面并收紧广场权限后，桌面测得 0.515 秒、5 个请求、50578 字节。该数据仅衡量本机模拟弱网的匿名首页，未覆盖公网 DNS、TLS、真实登录速度或生产并发。

## 参考实现

- [微软 eShop](https://github.com/dotnet/eShop/tree/main/src/WebApp/Components) 的目录与表单处理。
- [ASP.NET Core 模板](https://github.com/dotnet/aspnetcore/tree/main/src/ProjectTemplates/Web.ProjectTemplates/content/BlazorWeb-CSharp) 的 HTTP 认证边界。
- [ZauberCMS](https://github.com/YodasMyDad/ZauberCMS) 的前后台渲染划分。当前业务均用 Static SSR，后续按测量结果决定是否引入局部交互。

## Hangfire 后台任务

图片、群聊和延迟音频任务沿用旧版 Hangfire 方法签名、1.8 序列化设置及 PostgreSQL 默认 hangfire 架构。业务 JSON 继续使用 System.Text.Json。集中锁定 Hangfire 间接依赖的 Newtonsoft.Json 版本。

每个实例默认 2 个 Worker，可通过 Hangfire__WorkerCount 设置正整数。队列轮询间隔为 5 秒，为兼顾音频推送，计划任务检查间隔为 1 秒。短延时任务可能晚于计划时间执行。EF Core 与任务存储使用同一连接字符串。未指定时每池上限为 15，空闲回收时间为 120 秒。按实例和实际连接池数量规划总连接预算。

管理员登录后通过控制台的后台任务入口访问 /hangfire/。面板含任务参数，请限制管理员授权。已由业务代码捕获的失败以业务状态为准。未处理的异常走 Hangfire 重试机制。业务写入和入队分开提交，部署前检查未入队的记录，并避免重复推送。

升级前备份数据库并检查旧队列，停止旧消费者后再启动新版。无需清空 Hangfire 表。若使用过临时 mcp_jobs 版本，须先在原版本排空并核对失败记录。新版不会自动导入或删除该表。
