<p align="center">
  <img src="docs/images/OrchardScreen-512.png" width="88" height="88" alt="OrchardScreen">
</p>

<h1 align="center">OrchardScreen</h1>

<p align="center">开源的 macOS 屏幕共享客户端，支持 Windows 和 Linux。</p>

<p align="center">
  <a href="https://github.com/shenxianovo/OrchardScreen/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/OrchardScreen?include_prereleases&filter=v*&style=flat-square" alt="Release"></a>
  <a href="https://github.com/shenxianovo/OrchardScreen/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/shenxianovo/OrchardScreen/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/shenxianovo/OrchardScreen?style=flat-square" alt="License"></a>
  <img src="https://img.shields.io/badge/Windows-10%2F11-0078D4?style=flat-square" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/Linux-preview-FCC624?style=flat-square" alt="Linux（预览版）">
</p>

<p align="center"><a href="README.md">English</a> | 简体中文 · <a href="https://home.pwq.cat/projects/orchardscreen">项目主页</a></p>

---

在 Mac 上开启系统自带的**屏幕共享**，在 Windows 或 Linux 上通过局域网或 Tailscale 直接连接。Mac 端零安装，无需第三方账号或中转服务器，无头（未接显示器）Mac 也无需插 HDMI 欺骗器。

支持 Apple 高性能模式——HEVC 4:4:4 视频（Windows x64 支持 NVIDIA NVDEC 硬解，所有平台均支持软解）、AAC-ELD 系统音频、动态 Retina 虚拟屏、原生双轴平滑滚动、文字与图片双向剪贴板、把文件拖进画面复制到 Mac。

<!-- 截图或演示动图准备好后放在这里 -->

## 项目状态

OrchardScreen 正在积极开发中，尚未发布 1.0 版本。Linux 客户端为预览版。

本仓库是 [shenxianovo/OrchardScreen](https://github.com/shenxianovo/OrchardScreen) 的复刻（fork），项目最初始于该仓库。本页的徽章和下载链接均指向该仓库。由本复刻构建的最新版本是 [v0.4.1](https://github.com/Chidelma/OrchardScreen/releases/tag/v0.4.1)（2026-12-14）。版本变更见[更新日志](CHANGELOG.md)（英文）。

## 下载与运行

1. 在 Mac 上开启 **屏幕共享**（**系统设置 → 通用 → 共享**）。
2. 前往 [Releases](https://github.com/shenxianovo/OrchardScreen/releases)，按系统和处理器架构选择压缩包，文件名均以 `OrchardScreen-v<version>-` 开头。
3. 完整解压后按下表启动。在**附近**或 **Tailscale** 中选择 Mac，也可以输入 IP、`.local` 主机名或 Tailscale 名称，再用 macOS 登录用户名和密码连接。Windows 会将记住的密码存入凭据管理器。

| 下载 | 启动方式 | 系统要求 |
|---|---|---|
| `win-x64.zip` 或 `win-arm64.zip` | 打开 `OrchardScreen.exe` | Windows 10 2004+ 或 Windows 11 |
| `linux-x64.tar.gz` 或 `linux-arm64.tar.gz` | 用 `tar -xzf` 解压，在解压目录运行 `./orchardscreen` | glibc 2.35+、Fontconfig、ICU 和 X11 或 XWayland。播放声音需要 PulseAudio 客户端库，以及 PulseAudio 或启用了 PulseAudio 兼容服务的 PipeWire |

| 要求 | 说明 |
|---|---|
| Mac | 开启「屏幕共享」。高性能模式需 Apple Silicon + macOS 14+；旧设备或旧系统自动回退到标准 RFB |
| 网络 | 需直通 **TCP 5900** 与 **UDP 5900–5901**（局域网、Tailscale、WireGuard、ZeroTier）；仅转发 TCP 的隧道会回退到 RFB。**附近**使用局域网内的多播 DNS（UDP 5353） |

Windows 版本未签名，首次启动若触发 SmartScreen，点 **更多信息 → 仍要运行**（可用 `SHA256SUMS.txt` 校验）；弹出 Windows 防火墙提示时允许入站 UDP。

## Windows 使用说明

启动器的**所有 Mac** 中每台 Mac 只列出一次，当前在网络上的显示绿点。查看器标题栏放常用控制，其余在 **…** 菜单中。

| 操作 / 选项 | 说明 |
|---|---|
| `Ctrl+Alt+Shift+F` | 切换全屏（全屏时鼠标移至顶部中央呼出或固定悬浮条） |
| `Ctrl+Alt+Shift+M` | 打开会话菜单，包括缩放、剪贴板同步和修饰键映射 |
| `Ctrl+Alt+Shift+G` | 释放或恢复键盘捕获，以便使用 `Alt+Tab` 等本地快捷键 |
| `Ctrl+Alt+Shift+P` | 让鼠标在 Mac 的所有显示器间移动，不限于窗口里那块（Mac 有多块显示器且使用 HEVC 视频时；期间 Windows 鼠标停在窗口中央）。再按一次、释放键盘或切换窗口即恢复 Windows 鼠标 |
| **匹配窗口** | 随窗口大小动态调整 Mac 虚拟屏（Windows 缩放 ≥150% 时自动给 2× Retina）。需要高性能模式，Mac 拒绝时该项变灰；选 **Mac 主显示器**时不可用 |
| **适应 / 实际大小** | 适应窗口缩放（默认）或按 1:1 物理像素显示（带滚动条） |
| **修饰键** | 默认按物理位置映射（`Alt → Command, Win → Option`），可切换为按键帽映射 |

启动器**设置**：**语言**默认跟随 Windows（英文、简体中文或日文），也可以手动选择，重新启动后生效。显示和视频设置对后续新连接生效：**Mac 显示器**（匹配窗口、1080p、1080p Retina 2×、4K；或选 Mac 主显示器，不新建虚拟屏，直接显示 Mac 现有的主屏，适合 Mac 的显示器由其他软件管理的情况）、**HEVC 视频**（默认开）、**色彩深度**（RFB 模式 32 位 / 16 位色）、**保存连接指标**（默认关；打开后把每秒的计时数据写到 `%LOCALAPPDATA%\OrchardScreen\metrics\`，供提交问题时使用，**复制上次会话摘要**可复制最近一次连接的文本摘要）。**屏幕快照**（默认开）立即生效：连接期间每 30 秒保存一张 Mac 屏幕的小图，最大 640 × 400，用于该 Mac 的卡片；关闭后会删除所有图片。系统音频输出至 Windows 默认播放设备。

## Linux（预览版）

x64 和 arm64 客户端，启动器和设置与 Windows 相同（没有连接指标）。HEVC 4:4:4 视频使用软件解码，Mac 音频通过 PulseAudio 或 PipeWire 播放，剪贴板同步、拖放文件复制和**匹配窗口**与 Windows 一致。差异如下：

- 查看器工具栏在全屏时隐藏：按 `Ctrl+Alt+Shift+F` 退出全屏，按 `Ctrl+Alt+Shift+M` 打开菜单。
- 画面始终适应窗口；**实际大小**和 `Ctrl+Alt+Shift+P` 仅限 Windows。
- 界面语言跟随 `LANG`；中文和日文需要系统装有 CJK 字体，如 Noto Sans CJK。
- Mac 上的图片需要带 PNG 格式，截图和大多数应用都会提供。
- 按键输入 X 键盘布局基本层和 Shift 层的字符；死键按美式布局输入，暂不支持 AltGr 字符。
- 要记住密码，可安装 `secret-tool`（Debian 和 Ubuntu 的包名为 `libsecret-tools`）。

## 安全与加密

| 环节 | 机制 |
|---|---|
| 登录认证 | 仅使用 macOS 原生屏幕共享认证（security type 33）：4096 位 SRP-6a + PBKDF2-SHA-512 双向证明。不会降级到传统 VNC 密码认证，密码不经网络发送 |
| TCP 会话 | 认证后启用 Apple 加密记录层（AES-128-CBC，附带序列号与 SHA-1 完整性校验），保护画面更新、键鼠输入、剪贴板同步、文件传输与媒体密钥交换 |
| 音视频流 | 高性能模式的 UDP 视频与音频流使用 SRTP / SRTCP（AES-256-CTR + HMAC-SHA1-80 认证标签与防重放保护），密钥经已加密的 TCP 会话协商 |

协议没有外层 TLS，也不做主机公钥校验：连接初期握手和 `ServerInit` 元数据（如桌面名和初始尺寸）为明文，且 Apple 的 TCP 记录层使用的是较旧的 CBC + SHA-1 方案而非现代 AEAD。请勿将 5900 端口直接暴露到公网；在酒店 Wi-Fi 等不可信网络上，请通过 **Tailscale**、**WireGuard** 或其他 VPN 连接。

如需报告安全问题，请参阅 [SECURITY.md](SECURITY.md)（英文）。

## 开发与构建

需安装 **.NET 11 SDK**。在 Linux 上下载当前架构的 FFmpeg，运行测试并启动客户端（ARM 机器使用 `linux-arm64`）：

```sh
scripts/fetch-ffmpeg.sh
dotnet test
dotnet run --project src/OrchardScreen.Linux -r linux-x64
```

在 Windows 上使用 PowerShell 7。Windows on ARM 请将架构参数换为 `win-arm64` 和 `ARM64`。

```powershell
./scripts/fetch-ffmpeg.ps1
dotnet build src/OrchardScreen.Windows -r win-x64 -p:Platform=x64
dotnet test --project tests/OrchardScreen.Windows.Tests -r win-x64 -p:Platform=x64
```

两个下载脚本都会对照 `scripts/ffmpeg.sha256` 校验压缩包，并确认包内构建脚本与当前工作树一致，再安装到 `third_party/ffmpeg/<rid>/`。要从源码重新编译 FFmpeg，在 Ubuntu 22.04 上运行 `scripts/build-ffmpeg.sh <rid> <空输出目录>`。脚本开头列出了所需软件包，Linux 目标需要在相同架构的主机上构建。

各项目的职责与相互关系见 [docs/architecture.md](docs/architecture.md)（英文）。提交更改前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)（英文）。

协议参考：[RFC 6143](https://www.rfc-editor.org/rfc/rfc6143) + [Apple VNC High-Performance Extension](https://github.com/renegadelink/iShareScreen/blob/main/docs/apple_vnc_rfc.md)。

## 许可证

采用 [MIT](LICENSE) 许可证。发布压缩包内的 `THIRD-PARTY-NOTICES.txt` 列出了所有内置组件及其许可；Microsoft Windows App SDK 受包内 `licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt` 条款约束；FFmpeg 按 LGPL 2.1+ 分发，精确源码附在对应 `ffmpeg-*` Release 中。
