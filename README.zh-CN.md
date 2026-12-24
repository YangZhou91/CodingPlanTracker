# PlanMeter

[English](README.md) · **简体中文**

[![构建](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml/badge.svg)](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml)

PlanMeter 是一款面向 **LLM 编程套餐额度** 的轻量桌面悬浮小窗，支持 Windows 与 Linux。无需反复打开多个服务商的控制台，即可随时查看当前周期的剩余额度。

![Windows 桌面上的 PlanMeter 悬浮额度小窗示意](docs/widget-desktop.png)

*Windows 桌面场景示意图：根据小窗原图渲染，使用虚构示例额度，并非真实桌面截图。*

每行代表一个套餐。进度条显示**剩余额度**，标签显示当前限制额度的时间窗口（`5H` / `WEEK` / `MONTH`），旁边则显示距离该窗口重置的时间。

## 设置界面预览

在贯穿窗口高度的设置侧栏中，管理服务商连接、显示开关、常规偏好、网络及自动更新。

![PlanMeter 1.7.0 深色设置界面：服务商页面](docs/settings-providers-dark.png)

<details>
<summary>浅色主题</summary>

![PlanMeter 1.7.0 浅色设置界面：服务商页面](docs/settings-providers-light.png)

</details>

以上为 1.7.0 的 Linux 原生桌面应用在模拟模式下的实际截图，不包含真实账号凭据及额度数据。

## 支持的服务商

| 服务商 | 认证方式 |
|---|---|
| **Z.ai** | API Key（设置） |
| **Grok** | Device Code 设备授权登录（设置） |
| **OpenCode GO** | API Key（设置） |
| **MiniMax** | API Key（设置） |
| **Command Code（Beta）** | 个人套餐 API Key（设置中手动启用） |
| **Codex** | 只读使用本地 Codex CLI 认证文件；Windows 为 `%USERPROFILE%\.codex\auth.json` |

## 功能

- 始终置顶，输入时不抢占焦点（Linux 置顶行为取决于桌面环境）
- 剩余额度进度条、时间窗口标签和简洁的重置倒计时
- 悬停查看已使用百分比和完整重置时间
- 默认约每 10 分钟刷新一次，也支持手动刷新
- 可在设置中开启或关闭开机启动
- Windows 凭据使用 DPAPI 保存，日志中的令牌会被遮盖
- 无遥测；出站请求仅允许访问指定的服务商域名

## 系统要求

- Windows 10 / 11 或 Debian 12/13 amd64（Linux 桌面版）
- 从源码构建需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## 下载与运行

从 [GitHub Releases](https://github.com/YangZhou91/CodingPlanTracker/releases/latest) 下载当前平台的安装包。

Windows 源码运行：

```bash
dotnet run --project src/PlanMeter.App
```

右键点击悬浮小窗 → **Settings…**，即可添加 API Key、登录 Grok，或启用服务商。

Grok Build 的额度查询使用官方 CLI 的 credits JSON 接口（`cli-chat-proxy.grok.com/v1/billing?format=credits`）和 PlanMeter 自己通过设备授权获得的 OAuth 会话。旧 Web billing 接口已停用。额度请求返回 HTTP 403 时，应用会报访问错误并保留凭据，而不是强制重新登录；返回 401 时仅尝试一次受限续期。不复制 Grok CLI 账号令牌。

Command Code（Beta）需要手动启用，并使用用户在 [Studio API Keys](https://commandcode.ai/settings/keys) 创建的个人套餐 API Key。只读额度接口 `GET https://api.commandcode.ai/alpha/billing/credits` 来源于 [Command Code issue #675](https://github.com/CommandCodeAI/command-code/issues/675) 的社区报告，并非官方承诺稳定的使用量 API。仅根据接口明确返回的已使用量、上限展示 5 小时及每周额度；仅在返回完整月度窗口，或明确的月度包含额度与余额时展示月度信息。不猜测总额度、不调用模型、不读取 CLI 凭据、不购买额度。接口不支持、缺少数据或格式异常时会报错，而非显示剩余为零。仅在额度验证成功后保存 Key；GOAT 个人套餐仍需使用真实 Key 验证，未声明支持 Go 或组织套餐。

## 构建

Windows 自包含单文件可执行程序：

```bash
dotnet publish src/PlanMeter.App/PlanMeter.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

也可以运行 `pwsh scripts/publish-sign.ps1` 生成签名的单文件 EXE。

推送与版本匹配的 `v*` Git 标签会触发 GitHub Release 构建，上传 Windows 和 Linux 的发布资产。

## 隐私

PlanMeter 不发送遥测数据。Windows 手动添加的 Key 以 DPAPI 加密数据存放在 `%LOCALAPPDATA%\PlanMeter\credentials\` 下；Codex 的凭据只读，不会写回本地 Codex CLI 认证文件。

## Linux 桌面版

Linux 使用独立的 Avalonia 桌面应用，与 Windows WPF 应用共享 `PlanMeter.Core`。Windows WPF 和原有 DPAPI 凭据文件保持不变。在 Debian/Ubuntu 上安装 `libsecret-tools`，并在具备已解锁 Secret Service 密钥环的桌面会话中运行（例如 GNOME Keyring 或兼容服务）。

.NET 8 开发命令：

```bash
dotnet build src/PlanMeter.Linux
dotnet test tests/PlanMeter.Core.Tests --filter 'Category!=Dogfood&Category!=LinuxNative'
dotnet run --project src/PlanMeter.Linux -- --headless-smoke --preview-dir artifacts/previews
dotnet run --project src/PlanMeter.Linux -- --mock  # 原生桌面模拟，不访问真实账号或网络
dotnet run --project src/PlanMeter.Linux          # 实际服务商及本地系统密钥环
```

Linux 原生窗口提供服务商启用控制、额度和重置时间、手动刷新、凭据验证、Grok 设备授权、刷新间隔、主题和代理设置。模拟模式明确标注，不读取真实账号或写入配置。Linux 的手动 Key 和 PlanMeter 自有令牌通过当前桌面会话的 Secret Service 保存，不设不安全的明文回退；未能访问系统密钥环时，凭据保存会失败。Codex 认证源保持只读。Linux 不默认依赖本地 Clash 代理，可按需配置。

Linux Actions 流水线使用 Xvfb 运行原生冒烟测试并打包；仅在 Windows 之外跳过 Windows 专属 DPAPI/COM 测试。Linux 尚未实现全屏自动隐藏的完全一致性，不同合成器的置顶行为也可能有所差异。真实授权和密钥环环境需与模拟预览分开验证。

```bash
dotnet publish src/PlanMeter.Linux -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

### 桌面自动更新

Windows 和 Linux 桌面端启动时，以及运行期间每六小时检查 GitHub 最新稳定发行版；也可以在设置中手动选择 **Check for updates**。Updates 页面显示最新稳定版本及 GitHub Release Notes，即使当前版本已是最新也可以查看；更新说明以文本呈现，完整格式请点击 GitHub Releases。只有新版本提供对应平台资产及 GitHub SHA-256 摘要时才会提示更新。点击 **Install and restart**，应用将下载、校验并暂存到新的用户目录版本，在当前实例退出后启动。无需 sudo，不会覆盖运行中的程序，不会向 GitHub 发送服务商凭据。设置与 Secret Service 密钥环独立保留；失败时会清理临时文件。旧版本二进制文件会保留，可以用 `--no-update` 启动旧版而不进行托管版本重定向。

更新器支持 Linux x64 ZIP 和 Windows x64 单文件 EXE，仅选用对应平台资产。Linux 已通过隔离安装包启动验证，Windows 原生行为需要在 Windows 上验收。必须使用真实标签发布的安装包；Linux 模拟模式不会安装或访问 GitHub。Windows 与 Linux 的标签触发流水线要求标签版本与 Directory.Build.props 中的中央版本一致，并上传便携版 `PlanMeter.exe`、`PlanMeter-linux-x64.zip` 及 Windows Setup、Debian 安装包。

## 原生安装包和开机启动

- Windows：运行 `PlanMeter-Setup.exe`（当前用户安装），从开始菜单打开 PlanMeter。在 Settings → Startup 中通过 **Start with Windows** 开关控制开机启动。全新安装默认不会自动启用启动项；升级保留用户已选的开关并指向安装后的启动器。升级或卸载前关闭 PlanMeter。
- Debian 12/13 amd64 及兼容桌面：下载对应的 DEB 包，例如执行 `sudo apt install ./planmeter_1.7.0_amd64.deb`，然后从应用菜单或通过 `planmeter` 启动。在设置中通过 **Start PlanMeter when I sign in** 开关创建或删除当前用户的 XDG autostart 项，默认关闭。
- 两种安装包卸载时保留服务商凭据及用户设置。删除安装器管理的文件，保留用户数据中的暂存版本。安装过程不会默认开启开机启动。Debian 如需删除当前用户的 PlanMeter 启动项，应先在设置中关闭启动开关；系统级卸载不得修改每个用户的家目录。
- Windows 便携 EXE 与 Linux ZIP 仍可用于内置更新器。安装包是额外的 CI/Release 资产。原生 CI 会检查 Windows Setup 生命周期及 Debian 12/13 容器安装、模拟启动和卸载；未经标签发布的构建产物不是正式发行版。
