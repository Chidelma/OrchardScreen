<p align="center">
  <img src="docs/images/OrchardScreen-512.png" width="88" height="88" alt="OrchardScreen">
</p>

<h1 align="center">OrchardScreen</h1>

<p align="center">开源的 Windows 原生 macOS 屏幕共享客户端。</p>

<p align="center">
  <a href="https://github.com/shenxianovo/OrchardScreen/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/OrchardScreen?include_prereleases&filter=v*&style=flat-square" alt="Release"></a>
  <a href="https://github.com/shenxianovo/OrchardScreen/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/shenxianovo/OrchardScreen/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/shenxianovo/OrchardScreen?style=flat-square" alt="License"></a>
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?style=flat-square" alt="Windows 10/11 x64">
</p>

<p align="center"><a href="README.md">English</a> | 简体中文 · <a href="https://home.pwq.cat/projects/orchardscreen">项目主页</a></p>

---

在 Mac 上开启系统自带的**屏幕共享**，在 Windows 上通过局域网或 Tailscale 直接连接。Mac 端零安装，无需第三方账号或中转服务器，无头（未接显示器）Mac 也无需插 HDMI 欺骗器。

支持 Apple 高性能模式——HEVC 4:4:4 视频（NVIDIA NVDEC 硬解或其他显卡软解）、AAC-ELD 系统音频、动态 Retina 虚拟屏、原生双轴平滑滚动、文字与图片双向剪贴板、把文件拖进画面复制到 Mac——打包为约 29 MB 的绿色便携 WinUI 3 ZIP。

<!-- 截图或演示动图准备好后放在这里 -->

## 下载与运行

1. 在 Mac 上开启 **屏幕共享**（**系统设置 → 通用 → 共享**）。
2. 前往 [Releases](https://github.com/shenxianovo/OrchardScreen/releases) 下载 `OrchardScreen-v<version>-win-x64.zip`，解压后运行 `OrchardScreen.exe`。
3. 在 **Nearby**（附近）中选择你的 Mac（连接 Tailscale 时也可在 **On Tailscale** 中选择），或输入 IP、`.local` 主机名或 Tailscale 名称，使用 macOS 登录用户名和密码连接（记住密码会存入 Windows 凭据管理器）。

| 要求 | 说明 |
|---|---|
| Windows | Windows 10 2004+ 或 Windows 11，x64。NVIDIA 显卡使用 NVDEC 硬解，AMD/Intel 显卡走 CPU 软解 |
| Mac | 开启「屏幕共享」。高性能模式需 Apple Silicon + macOS 14+；旧设备或旧系统自动回退到标准 RFB |
| 网络 | 需直通 **TCP 5900** 与 **UDP 5900–5901**（局域网、Tailscale、WireGuard、ZeroTier）；仅转发 TCP 的隧道会回退到 RFB。**Nearby** 使用局域网内的多播 DNS（UDP 5353） |

当前预览版未签名，首次启动若触发 SmartScreen，点 **更多信息 → 仍要运行**（可用 `SHA256SUMS.txt` 校验）；弹出 Windows 防火墙提示时允许入站 UDP。

## 使用说明

*(客户端界面目前为英文，下表保留对应选项名方便对照。)*

| 操作 / 选项 | 说明 |
|---|---|
| `Ctrl+Alt+Shift+F` | 切换全屏（全屏时鼠标移至顶部中央呼出悬浮条） |
| `Ctrl+Alt+Shift+M` | 打开会话菜单（缩放、剪贴板同步、修饰键映射） |
| `Ctrl+Alt+Shift+G` | 释放或恢复键盘捕获，以便使用 `Alt+Tab` 等本地快捷键 |
| `Ctrl+Alt+Shift+P` | 让鼠标在 Mac 的所有显示器间移动，不限于窗口里那块（Mac 有多块显示器且使用 HEVC 视频时；期间 Windows 鼠标停在窗口中央）。再按一次、释放键盘或切换窗口即恢复 Windows 鼠标 |
| **Match window** | 随窗口大小动态调整 Mac 虚拟屏（Windows 缩放 ≥150% 时自动给 2× Retina），旧画面会平滑过渡到新画面。需要高性能模式：Mac 拒绝高性能模式时该项变灰，画面保持 Mac 自身的比例。选 **Mac's main display** 时不可用 |
| **Fit / Actual size** | 适应窗口缩放（默认）或按 1:1 物理像素显示 |
| **Modifier keys** | 默认按物理位置映射（`Alt → Command, Win → Option`），可切换为按键帽映射 |

启动器 **Settings**（对后续新连接生效）：**Mac display**（`Match window`、1080p、1080p Retina 2×、4K；或选 `Mac's main display`，不新建虚拟屏，直接显示 Mac 现有的主屏，适合 Mac 的显示器由其他软件管理的情况）、**HEVC video**（默认开）、**Color depth**（RFB 模式 32 位 / 16 位色）、**Save connection metrics**（默认关；打开后把每秒的计时数据写到 `%LOCALAPPDATA%\OrchardScreen\metrics\`，供提交问题时使用，**Copy last session summary** 可复制最近一次连接的文本摘要）。系统音频输出至 Windows 默认播放设备。

## 开发与构建

需安装 **.NET 11 SDK**。

```sh
dotnet test
```

Windows x64 构建客户端与原生测试（`scripts/build-ffmpeg.sh` 可从源码重新编译内置的精简 LGPL FFmpeg）：

```powershell
./scripts/fetch-ffmpeg.ps1
dotnet build src/OrchardScreen.Windows
dotnet test --project tests/OrchardScreen.Windows.Tests
```

协议参考：[RFC 6143](https://www.rfc-editor.org/rfc/rfc6143) + [Apple VNC High-Performance Extension](https://github.com/renegadelink/iShareScreen/blob/main/docs/apple_vnc_rfc.md)。

## 许可证

采用 [MIT](LICENSE) 许可证。发布压缩包内的 `THIRD-PARTY-NOTICES.txt` 列出了所有内置组件及其许可；Microsoft Windows App SDK 受包内 `licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt` 条款约束；FFmpeg 按 LGPL 2.1+ 分发，精确源码附在对应 `ffmpeg-*` Release 中。
