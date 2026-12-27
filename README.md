# 🖥 LocalRemoteDesktop v2 — 低延迟远程桌面

基于 **DXGI Desktop Duplication** 的远程桌面工具，带独立主窗口。支持实时屏幕传输、鼠标键盘控制、剪贴板同步、文件传输。

## ✨ 特性

- **DXGI 屏幕捕获** — 使用 Windows Desktop Duplication API，延迟 **~8ms**（vs 旧版 GDI ~38ms），与显示器 **VSync 同步**
- **只发变化区域** — 用 DXGI 脏矩形只编码变化的那一块，静止界面带宽大幅下降
- **画质可调** — 主窗口可选 60 / 75 / 85 / 90 / 95 五档，默认 85，切换后下一帧生效
- **零角色切换** — 每台电脑既是"被控端"也是"主控端"，主窗口一键连接
- **文件传输** — 拖拽文件/文件夹到远程窗口即可发送
- **剪贴板同步** — 双向自动同步文本
- **单实例** — 重复启动会提示「已经运行」并退出，不会去抢已被占用的端口
- **局域网直连** — 无需访问码、无需配置，输入 IP 即连
- **全屏 / 窗口化** — F11 一键切换，Esc 退出
- **实时统计栏** — 显示 FPS、带宽、RTT、分辨率；F12 固定显示
- **主窗口** — 显示本机地址与连接状态，画质与开机自启都在窗口里设置
- **连接历史** — 最近 20 条记录

> ⚠️ **安全说明**：本版本为局域网明文直连，**无认证、无加密、无接入确认**。
> 局域网内任何能访问 8932 端口的设备都可以直接连接并操作本机。
> 请只在完全可信的网络中使用；不要在连有不可信设备的网络里运行。

## 性能对比（vs 旧版 GDI 方案）

| 项目 | 旧版 (GDI + Tile) | 新版 (DXGI + 全帧) |
|------|------------------|-------------------|
| 截屏延迟 | ~38ms | **~8ms** |
| 变化检测 | `GetPixel()` 逐像素（慢） | GPU 全帧自动检测 |
| 纹理拷贝 | CPU 内存 | GPU 显存 → CPU |
| VSync 同步 | 无（Timer 轮询） | **原生支持** |
| 帧率 | 不稳定的 30-50fps | 取决于变化区域大小，见下方说明 |
| 4K 支持 | 受限 | **完全支持** |

> **关于帧率**：画面帧率取决于桌面变化量、JPEG 编码耗时和网络带宽。静止桌面不产生新帧，统计栏 FPS 会显示 0，这是正常的。
> 统计栏的 FPS 只统计真正显示到屏幕上的画面帧（心跳、文件等协议帧不计入），RTT 是心跳往返时间，不等于画面延迟。
> 1080p / 4K 下的实测帧率尚未纳入本仓库，以现场双机测试结果为准。

## 架构

```
被控端 (Server)                      控制端 (Client)
    │                                      │
    ├─ DXGICapture (GPU 截屏)              │
    │   └─ OutputDuplication               │
    ├─ ScreenCapture (变化检测 + JPEG)      │
    ├─ RemoteServer (TCP 发送) ◄──────────►├─ RemoteClient (TCP 接收)
    ├─ InputSimulator (输入注入) ◄─────────┤  (鼠标/键盘事件)
    ├─ 剪贴板同步 ◄──────────────────────►  │
    └─ 文件接收 ◄──────────────────────────┘  (文件传输)
```

## 使用方式

- **被控端** — 启动程序，主窗口会显示本机地址，并自动监听端口 8932
- **控制端** — 在主窗口点"连接远程电脑" → 输入对方 IP 地址，直接连接
- **最近连接** — 主窗口下拉框可直接选历史地址
- **第二台控制端** — 已有远程会话时，新申请不会拿到任何权限，也不会挤掉当前会话

### 快捷键（远程窗口内）

| 键 | 功能 |
|----|------|
| F11 | 全屏/窗口化 |
| Escape | 断开连接 |
| Ctrl+F | 发送文件 |
| F12 | 固定统计栏 |
| 拖拽文件 | 发送文件/文件夹 |

## 🔧 技术栈

| 层 | 技术 |
|---|------|
| UI | WPF (.NET Framework 4.6.2) |
| 屏幕捕获 | **DXGI Desktop Duplication** (via SharpDX) |
| 图像编码 | GDI+ JPEG 全帧 |
| 网络 | TCP (TcpClient / TcpListener)，二进制协议，明文传输 |
| 输入模拟 | Win32 `SendInput` |

## 📦 协议帧格式

```
[类型 1 byte] [长度 4 byte LE] [数据体]
```

| 类型 | 值 | 方向 | 说明 |
|------|----|------|------|
| ScreenInfo | 0x20 | S→C | 屏幕分辨率 |
| TileImage | 0x21 | S→C | 画面区域，payload: [2B X][2B Y][2B W][2B H][JPEG] |
| TileEnd | 0x22 | S→C | 帧结束标记 |
| SessionInfo | 0x23 | S→C | 会话能力位（1 byte） |
| MouseMove | 0x02 | C→S | 归一化坐标 (0.0–1.0) |
| MouseLeft/RightDown/Up | 0x03-06 | C→S | 鼠标按钮 |
| MouseWheel | 0x07 | C→S | 滚轮 |
| KeyDown/Up | 0x08/09 | C→S | 虚拟键码 |
| FileRequest/Accept/Reject/Data/End | 0x10-14 | 双向 | 文件传输 |
| ClipboardText | 0x15 | 双向 | UTF8 剪贴板文本 |
| Heartbeat | 0xFF | 双向 | 延迟测量 |

## 构建

```powershell
# 需要 Visual Studio 2022 或 dotnet CLI + .NET Framework 4.6.2 SDK
dotnet restore
dotnet build -c Release
```

或直接在 Visual Studio 中打开 `LocalRemoteDesktop.sln` → 生成。

### NuGet 依赖

- `SharpDX` / `SharpDX.Direct3D11` / `SharpDX.DXGI` — DXGI Desktop Duplication
- `System.ValueTuple` — 元组支持

## 最低要求

- **操作系统**: Windows 8.1 以上（DXGI Desktop Duplication 需要）
- **运行时**: .NET Framework 4.6.2
- **显卡**: 任何支持 DirectX 11.0 的 GPU

## 项目结构

```
LocalRemoteDesktop/
├── App.xaml(.cs)              # 程序入口 + 启动监听
├── ClientWindow.xaml(.cs)     # 远程桌面查看窗口
├── ServerRunner.cs            # 被控端控制器（会话授权 + 输入释放）
├── Capture/
│   ├── DXGICapture.cs         # DXGI 桌面复制（核心升级）
│   └── ScreenCapture.cs       # 变化检测 + JPEG 编码
├── Input/
│   ├── InputSimulator.cs      # 鼠标键盘模拟
│   └── InputSession.cs        # 按会话记录按下状态，断开时统一释放
├── Network/
│   ├── RemoteClient.cs        # TCP 客户端
│   └── RemoteServer.cs        # TCP 服务端（局域网直连）
├── Models/
│   ├── ProtocolFrame.cs       # 二进制协议
│   ├── FrameType.cs           # 帧类型枚举
│   └── SessionPermissions.cs  # 会话能力位
└── Utils/
    ├── VirtualDisplayManager.cs  # 虚拟显示器驱动
    ├── ConnectionHistory.cs      # 连接历史
    └── ArgumentParser.cs         # 命令行参数
```

## 与 v1 的差异

- **新增**：DXGI Desktop Duplication 捕获引擎
- **新增**：被控端按会话记录按下状态，断线或切换会话时统一释放键鼠
- **新增**：新会话先发分辨率与完整首帧，静止桌面重连也能立即出图
- **移除**：访问码认证与加密传输（改为局域网明文直连）
- **移除**：128x128 固定分块与 GetPixel 逐像素检测（改为 DXGI 脏矩形驱动）
- **移除**：旧 `LauncherWindow` 选择器
- **改进**：只编码变化区域，vsync 同步
- **改进**：去掉固定 16ms 帧间隔，编码完立即取下一帧
- **改进**：`ServerRunner` 精简了帧调度逻辑
- **改进**：FPS 只统计实际显示的画面帧，延迟标注为 RTT

## 连接与画面恢复

控制端每 2 秒发送一次心跳。两端的同步网络读取超时均为 15 秒，等待数据超时会记录到程序目录的 `frames.log` 并断开。正常静止桌面仍有心跳应答。被控端在会话结束时释放按住的键鼠、清理未完成的接收文件，并丢弃待发画面。

切换分辨率后，控制端丢弃旧尺寸的解码结果。遇到损坏的 JPEG、缺失底图或越界区域时，控制端请求完整画面，仍未恢复时随心跳重试。补图请求需要新版被控端支持。键鼠和剪贴板命令在后台发送，连续鼠标移动可合并。待发命令达到 256 条且无法合并时会断开，防止只丢失释放键的命令。

## 离线回归

在 64 位 Windows 上，从仓库根目录运行以下 PowerShell 命令。测试使用隐藏的 WPF 窗口和本机回环端口，不采集真实桌面，不注入键鼠。最后一项会等待约 15 秒验证读取超时。

```powershell
dotnet build -c Release
.\tests\Run.ps1
```

## 常见问题

**左上角不断出现缩小的远程窗口**

先按 Esc 退出已有远程窗口，再单向连接。查看被控电脑主窗口中标有 WLAN 或以太网的地址，避免填写控制端自己的 IP 或虚拟机网卡地址。2.1.1 会检查本机地址和正在进行的反向连接。F12 的「收图 / 显示」是累计数，静止桌面即使 FPS 为零也能确认之前是否出过画面。

**已连接，有分辨率和带宽，但白屏且 FPS 一直为 0**

先退出两台电脑上的旧程序，再从同一份新版目录启动。部分旧版控制端把带坐标的区域画面当成整张 JPEG，无法解码。新版控制端兼容直接发送的整屏 JPEG 和带 8 字节坐标、尺寸的区域 JPEG。只更新被控端无法修复旧控制端的解码问题。

**开启 HDR 后，远程画面发白或偏色**

在被控端查看程序目录中的 `frames.log`。每段统计的第一行包含采集方式和像素格式。出现 `R16G16B16A16_Float` 时，程序会按该显示器的 SDR 白色亮度把浮点桌面转换为 sRGB，再编码为 JPEG。超过 SDR 范围的高光会被截断。若显示 `B8G8R8A8_UNorm`，本次采集使用普通 8 位画面。调整系统的 SDR 内容亮度后，重启被控端可重新读取亮度。

**启动时提示「端口 8932 已被占用」**

说明已有别的程序（或本程序的旧实例）占着 8932。先查占用者：

```powershell
netstat -ano | findstr :8932
```

最后一列是进程 PID，用任务管理器结束它，或执行 `taskkill /PID <pid> /F`。

**提示「LocalRemoteDesktop 已经在运行」**

程序是单实例的，任务栏里已经有一份在跑，切换到它的窗口即可。

**连不上远程电脑**

确认对方已启动本程序、双方在同一局域网、Windows 防火墙放行了 8932 端口。
## 许可证

MIT
