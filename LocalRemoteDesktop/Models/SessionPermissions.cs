using System;

namespace LocalRemoteDesktop.Models
{
    /// <summary>
    /// 被控端授予某个会话的能力。无认证版本恒为 <see cref="All"/>，
    /// 保留位定义是为了控制端仍能按能力决定是否注入输入，后续恢复分项授权时不用改协议。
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

        /// <summary>全部能力</summary>
        All = ControlInput | SyncClipboard | ReceiveFiles,
    }
}
