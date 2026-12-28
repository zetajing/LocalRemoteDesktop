namespace LocalRemoteDesktop.Models
{
    public enum FrameType : byte
    {
        /// <summary>屏幕图像帧 (Server → Client)</summary>
        ScreenImage = 0x01,

        /// <summary>鼠标移动 (Client → Server)</summary>
        MouseMove = 0x02,

        /// <summary>鼠标左键按下</summary>
        MouseLeftDown = 0x03,

        /// <summary>鼠标左键释放</summary>
        MouseLeftUp = 0x04,

        /// <summary>鼠标右键按下</summary>
        MouseRightDown = 0x05,

        /// <summary>鼠标右键释放</summary>
        MouseRightUp = 0x06,

        /// <summary>鼠标滚轮 (Client → Server)</summary>
        MouseWheel = 0x07,

        /// <summary>键盘按键按下 (Client → Server)</summary>
        KeyDown = 0x08,

        /// <summary>键盘按键释放 (Client → Server)</summary>
        KeyUp = 0x09,

        /// <summary>文件传输请求 (Client → Server) payload: 文件名(UTF8)</summary>
        FileRequest = 0x10,

        /// <summary>文件传输接受 (Server → Client)</summary>
        FileAccept = 0x11,

        /// <summary>文件传输拒绝 (Server → Client)</summary>
        FileReject = 0x12,

        /// <summary>文件数据块 (Client → Server) payload: 4字节序号 + 数据</summary>
        FileData = 0x13,

        /// <summary>文件传输完成 (Client → Server)</summary>
        FileEnd = 0x14,

        /// <summary>剪贴板文本同步 (双向) payload: UTF8文本</summary>
        ClipboardText = 0x15,

        /// <summary>文件传输最终结果 (Server → Client)</summary>
        FileTransferResult = 0x16,

        /// <summary>协商后使用，负载为原文件消息类型、4 字节传输编号及原负载。</summary>
        FileEnvelope = 0x17,

        /// <summary>心跳</summary>
        Heartbeat = 0xFF,

        // ---- Tile 流加速 ----

        /// <summary>屏幕信息 (Server → Client) 建立画布，分块模式下 0×0 表示采集暂不可用</summary>
        ScreenInfo = 0x20,

        /// <summary>方块画面更新 (Server → Client) payload: [2byte X][2byte Y][2byte W][2byte H][JPEG数据]</summary>
        TileImage = 0x21,

        /// <summary>Tile本帧发送完毕 (Server → Client) 通知客户端刷新画面</summary>
        TileEnd = 0x22,

        // ---- 会话授权（服务端在每个新会话开始时下发，控制端据此决定是否注入输入）----

        /// <summary>会话能力 (Server → Client) payload: [1byte 能力位]</summary>
        SessionInfo = 0x23,

        /// <summary>请求下一次发送完整底图，旧版接收端会忽略此空帧。</summary>
        RequestFullFrame = 0x24,

        // ---- 高清画质协议（新控制端在 SessionInfo 声明支持后才会收到以下画面帧）----

        /// <summary>控制端请求本会话画质 (Client → Server) payload: [1B 协议版本][1B 模式][1B JPEG质量][1B 保留]</summary>
        QualityRequest = 0x25,

        /// <summary>被控端回报实际生效的画质与编码能力 (Server → Client)</summary>
        QualityState = 0x26,

        /// <summary>分块画面批次 (Server → Client)，一帧可拆成多个批次，批次内可含纯色/Raw/PNG/JPEG 分块</summary>
        TileBatch = 0x27,

        /// <summary>远端光标位置/形状 (Server → Client)，独立于图像帧以保证鼠标低延迟</summary>
        CursorUpdate = 0x28,
    }
}
