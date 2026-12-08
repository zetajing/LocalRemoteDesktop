using System;

namespace LocalRemoteDesktop.Models
{
    /// <summary>
    /// 被控端授予某个会话的能力。默认只读：没有任何位就是「仅查看」。
    /// </summary>
    [Flags]
    public enum SessionPermissions : byte
    {
        None = 0,

        /// <summary>允许注入鼠标与键盘</summary>
        ControlInput = 1 << 0,

        /// <summary>允许双向同步剪贴板文本</summary>
        SyncClipboard = 1 << 1,

        /// <summary>允许向被控端桌面写入文件</summary>
        ReceiveFiles = 1 << 2,
    }

    /// <summary>被控端对连接请求的裁决结果。</summary>
    public enum SessionVerdict
    {
        /// <summary>同意接入，并授予请求的能力</summary>
        Approve,

        /// <summary>同意接入，但仅限查看</summary>
        ApproveViewOnly,

        /// <summary>拒绝接入</summary>
        Deny,
    }
}
