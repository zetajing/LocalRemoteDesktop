using System;
using System.Threading;

namespace LocalRemoteDesktop.Utils
{
    /// <summary>
    /// 单实例守卫。第二个实例会立刻知道自己不该继续启动，避免去抢已被占用的监听端口。
    /// </summary>
    public sealed class SingleInstanceGuard : IDisposable
    {
        private const string MutexName = @"Local\LocalRemoteDesktop.SingleInstance";

        private Mutex _mutex;
        private bool _ownsMutex;

        /// <summary>
        /// 尝试成为唯一实例。返回 true 表示本进程持有实例锁；
        /// 返回 false 表示已有实例在运行，调用方应直接退出。
        /// </summary>
        public bool TryAcquire()
        {
            // 用 Local\ 前缀而非 Global\：只在当前登录会话内互斥，
            // 不同用户各开一份互不干扰。
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            _ownsMutex = createdNew;

            if (!createdNew)
            {
                // 没拿到锁时不要留着这个句柄。
                _mutex.Dispose();
                _mutex = null;
            }

            return createdNew;
        }

        public void Dispose()
        {
            if (_mutex == null)
                return;

            try
            {
                if (_ownsMutex)
                    _mutex.ReleaseMutex();
            }
            catch (ApplicationException ex)
            {
                // 当前线程并不持有该互斥体（例如在别的线程释放），无需处理。
                System.Diagnostics.Debug.WriteLine(
                    $"[SingleInstance] ReleaseMutex failed: {ex.Message}");
            }
            finally
            {
                _mutex.Dispose();
                _mutex = null;
                _ownsMutex = false;
            }
        }
    }
}
