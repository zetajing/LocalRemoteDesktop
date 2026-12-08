# 🖥 LocalRemoteDesktop v2 — 低延迟远程桌面

基于 **DXGI Desktop Duplication** 的远程桌面工具，运行在 Windows 系统托盘中。支持实时屏幕传输、鼠标键盘控制、剪贴板同步、文件传输。

## ✨ 特性

- **DXGI 屏幕捕获** — 使用 Windows Desktop Duplication API，延迟 **~8ms**（vs 旧版 GDI ~38ms），与显示器 **VSync 同步**
- **全帧 JPEG 传输** — 移除旧的 Tile 瓦片系统，直接全帧编码，高分辨率下带宽效率更优
- **零角色切换** — 每台电脑既是"被控端"也是"主控端"，右键托盘一键连接
- **文件传输** — 拖拽文件/文件夹到远程窗口即可发送
- **剪贴板同步** — 双向自动同步文本
- **访问码认证** — 默认使用 8 位可读访问码，可在托盘菜单中查看、复制、重新生成或关闭
- **本机确认接入** — 通过访问码认证后仍需被控端弹窗确认，可选「允许控制 / 仅查看 / 拒绝」，30 秒无操作自动拒绝
- **默认最小授权** — 仅查看时不注入键鼠、不同步剪贴板、不接收文件
- **断线释放输入** — 被控端按会话记录已按下的键和鼠标按钮，断线或切换会话时统一释放
- **全屏 / 窗口化** — F11 一键切换，Esc 退出
- **实时统计栏** — 显示 FPS、带宽、RTT、分辨率；F12 固定显示
- **开机自启** — 托盘菜单一键开关
- **连接历史** — 最近 20 条记录

## 性能对比（vs 旧版 GDI 方案）

| 项目 | 旧版 (GDI + Tile) | 新版 (DXGI + 全帧) |
|------|------------------|-------------------|
| 截屏延迟 | ~38ms | **~8ms** |
| 变化检测 | `GetPixel()` 逐像素（慢） | GPU 全帧自动检测 |
| 纹理拷贝 | CPU 内存 | GPU 显存 → CPU |
| VSync 同步 | 无（Timer 轮询） | **原生支持** |
| 帧率 | 不稳定的 30-50fps | 取决于变化内容，见下方说明 |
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

- **被控端** — 启动程序，自动后台监听端口 8932
- **控制端** — 右键托盘图标 → 连接远程电脑 → 输入 IP 地址；访问码开关必须与远程端一致
- **左键单击托盘图标**快速连接
- **接入确认** — 连接发起后，被控端会弹窗确认；确认前控制端显示「等待被控端确认接入」，不会出画面
- **第二台控制端** — 已有远程会话时，新申请直接收到「被控端已有远程会话」，不会挤掉当前会话

访问码默认启用。托盘菜单会直接显示本机访问码，连接窗口中的访问码也会明文显示，方便人工查看和转发。关闭访问码后，任何能访问本机 8932 端口的设备都可以直接连接（仍需本机弹窗确认），请只在可信网络中使用。

### 会话能力

| 裁决 | 键鼠控制 | 剪贴板同步 | 接收文件 |
|------|---------|-----------|---------|
| 允许控制 | ✅ | ✅ | ✅ |
| 仅查看 | ❌ | ❌ | ❌ |
| 拒绝 / 超时 | — 连接被关闭 — | | |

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
| 网络 | TCP (TcpClient / TcpListener)，二进制协议 |
| 输入模拟 | Win32 `SendInput` |

## 📦 协议帧格式

```
[类型 1 byte] [长度 4 byte LE] [数据体]
```

| 类型 | 值 | 方向 | 说明 |
|------|----|------|------|
| ScreenInfo | 0x20 | S→C | 屏幕分辨率 |
| TileImage | 0x21 | S→C | **全帧 JPEG 数据**（不再分 Tile） |
| TileEnd | 0x22 | S→C | 帧结束标记 |
| SessionInfo | 0x23 | S→C | 会话能力位（1 byte） |
| SessionEnd | 0x24 | S→C | 会话结束原因（UTF8），随后关闭连接 |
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
├── App.xaml(.cs)              # 程序入口 + 系统托盘
├── ClientWindow.xaml(.cs)     # 远程桌面查看窗口
├── ConnectionApprovalDialog   # 被控端接入确认弹窗
├── ServerRunner.cs            # 被控端控制器（会话授权 + 输入释放）
├── Capture/
│   ├── DXGICapture.cs         # DXGI 桌面复制（核心升级）
│   └── ScreenCapture.cs       # 变化检测 + JPEG 编码
├── Input/
│   ├── InputSimulator.cs      # 鼠标键盘模拟
│   └── InputSession.cs        # 按会话记录按下状态，断开时统一释放
├── Network/
│   ├── RemoteClient.cs        # TCP 客户端
│   └── RemoteServer.cs        # TCP 服务端（认证 → 本机确认 → 放行）
├── Models/
│   ├── ProtocolFrame.cs       # 二进制协议
│   ├── FrameType.cs           # 帧类型枚举
│   └── SessionPermissions.cs  # 会话能力位与裁决结果
└── Utils/
    ├── VirtualDisplayManager.cs  # 虚拟显示器驱动
    ├── ConnectionHistory.cs      # 连接历史
    └── ArgumentParser.cs         # 命令行参数
```

## 与 v1 的差异

- **新增**：DXGI Desktop Duplication 捕获引擎
- **新增**：本机确认接入（允许控制 / 仅查看 / 拒绝），会话能力位控制键鼠、剪贴板与文件接收
- **新增**：被控端按会话记录按下状态，断线或切换会话时统一释放键鼠
- **新增**：新会话先发分辨率与完整首帧，静止桌面重连也能立即出图
- **移除**：Tile 瓦片系统（128x128 分块 + 逐块 JPEG + `GetPixel` 逐像素检测）
- **移除**：旧 `LauncherWindow` 选择器
- **改进**：全帧压缩传输，vsync 同步
- **改进**：`ServerRunner` 精简了帧调度逻辑
- **改进**：FPS 只统计实际显示的画面帧，延迟标注为 RTT

## 许可证

MIT
